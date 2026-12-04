//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Debugging;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Logging.Profiling;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

using ELFSharp.ELF;
using ELFSharp.UImage;

namespace Antmicro.Renode.Peripherals.CPU
{
    /// <summary>
    /// <see cref="BaseCPU"/> implements <see cref="ICluster{T}"/> interface
    /// to seamlessly handle either cluster or CPU as a parameter to different methods.
    /// </summary>
    public abstract class BaseCPU : CPUCore, ICluster<BaseCPU>, ICPU, IDisposable, ITimeSink, IInitableCPU
    {
        // Upper bound on a single realtime catch-up nap at the end of a round
        // (see its use below) - keeps a large ElapsedVirtualHostTimeDifference
        // backlog from turning into one multi-minute uninterruptible sleep.
        private static readonly TimeInterval MaxRealtimeCatchUpSleep = TimeInterval.FromMilliseconds(200);

        public virtual void InitFromElf(IELF elf)
        {
            if(elf.GetBitness() > (int)bitness)
            {
                throw new RecoverableException($"Unsupported ELF format - trying to load a {elf.GetBitness()}-bit ELF on a {(int)bitness}-bit machine");
            }

            this.Log(LogLevel.Info, "Setting PC value to 0x{0:X}.", elf.GetEntryPoint());
            SetPCFromEntryPoint(elf.GetEntryPoint());
        }

        public virtual void Reset()
        {
            isAborted = false;
            Pause();
            EmulationState = EmulationCPUState.InReset;
        }

        public virtual void Dispose()
        {
            DisposeInner();
        }

        public void SkipTime(TimeInterval amountOfTime)
        {
            var instructions = amountOfTime.ToCPUCycles(PerformanceInMips, out var residuum);
            if(residuum > 0)
            {
                // We want to execute instructions for at least required amount of time, so we should add
                // instructions += ceil(residuum / TicksPerMicrosecond) * PerformanceInMips
                // As residuum < TicksPerMicrosecond by definition, ceiling of it will be always 1
                instructions += PerformanceInMips;
                var newInterval = TimeInterval.FromCPUCycles(instructions, PerformanceInMips, out var _);
                this.Log(LogLevel.Warning, "Conversion from time to instructions is not exact, real time skipped: {0}", newInterval);
            }
            SkipInstructions += instructions;
        }

        public virtual void SyncTime()
        {
            // by default do nothing
        }

        public ulong Step(int count = 1)
        {
            if(isAborted)
            {
                this.Log(LogLevel.Warning, "Ignoring stepping on an aborted CPU");
                return PC;
            }
            if(HasAnyHaltingCondition)
            {
                this.Log(LogLevel.Warning, "Ignoring stepping on a halted CPU");
                return PC;
            }

            lock(singleStepSynchronizer.Guard)
            {
                ExecutionMode = ExecutionMode.SingleStep;

                // If the TimeHandle is already waiting to be unblocked, it missed
                // step synchronization phase. Let's interrupt it and go back to step synchronization.
                // If we don't do so we risk freeze in a scenario when one CPU is already in SingleStep mode.
                if(TimeHandle.SourceSideActive)
                {
                    // It's ok to Interrupt here even if we wouldn't block
                    // since we will just repeat the time request.
                    bool success = false;
                    TimeHandle.Interrupt(ref success);
                }

                // Starting emulation has to be done after changing ExecutionMode. Otherwise, continuous CPUs won't be waiting for step command.
                var emulation = EmulationManager.Instance.CurrentEmulation;
                if(!emulation.IsStarted)
                {
                    var emulationCPUs = emulation.Machines.SelectMany(x => x.SystemBus.GetCPUs());
                    var continuousCPUs = emulationCPUs.Where(x => x.ExecutionMode == ExecutionMode.Continuous);
                    if(continuousCPUs.Any())
                    {
                        this.Log(LogLevel.Info, "Automatically starting all CPUs due to '{0}' including CPUs with {1} {2}: {3}", nameof(Step),
                            ExecutionMode.Continuous, nameof(ExecutionMode), Misc.PrettyPrintCollection(continuousCPUs, x => x.GetName())
                            );
                    }
                    emulation.StartAll();
                }
                else
                {
                    Resume();
                }

                this.Log(LogLevel.Noisy, "Stepping {0} step(s)", count);

                var th = TimeHandle;
                if(th != null)
                {
                    th.DeferredEnabled = true;
                }

                // Invoking this to allow virtual time to be granted, without setting currentHaltedState to false
                if(!IsSingleStepBlocking)
                {
                    UpdateHaltedState(ignoreExecutionMode: true);
                }

                singleStepSynchronizer.CommandStep(count);
                singleStepSynchronizer.WaitForStepFinished();

                UpdateHaltedState();

                return PC;
            }
        }

        public void DelayStepCommand()
        {
            singleStepSynchronizer.DelayStepCommand();
        }

        public virtual void InitFromUImage(UImage uImage)
        {
            this.Log(LogLevel.Info, "Setting PC value to 0x{0:X}.", uImage.EntryPoint);
            SetPCFromEntryPoint(uImage.EntryPoint);
        }

        public void ContinueAndEnterStepModeAfterFinishingTimeInterval()
        {
            ExecutionMode = ExecutionMode.Continuous;
            enterStepModeAfterFinishingTimeInterval = true;
        }

        public IEnumerator<BaseCPU> GetEnumerator()
        {
            return Clustered.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return Clustered.GetEnumerator();
        }

        public virtual uint CheckExternalPermissions(ulong address)
        {
            return 1;
        }

        public abstract ExecutionResult ExecuteInstructions(ulong numberOfInstructionsToExecute, out ulong numberOfExecutedInstructions);

        public bool DebuggerConnected { get; set; }

        public bool IsPaused => isPausedRequested;

        public virtual ExecutionMode ExecutionMode
        {
            get
            {
                return executionMode;
            }

            set
            {
                lock(singleStepSynchronizer.Guard)
                {
                    if(executionMode == value)
                    {
                        return;
                    }

                    executionMode = value;

                    singleStepSynchronizer.Enabled = IsSingleStepMode;
                    UpdateHaltedState();
                }
            }
        }

        public ulong SkippedInstructions { get; private set; }

        public TimeHandle TimeHandle
        {
            get
            {
                return timeHandle;
            }

            set
            {
                this.Trace("Setting a new time handle");
                timeHandle?.Dispose();
                lock(haltedLock)
                {
                    timeHandle = value;
                    timeHandle.Enabled = !currentHaltedState;
                    timeHandle.PauseRequested += RequestPause;
                    timeHandle.StartRequested += StartCPUThreadTimeHandle;
                }
            }
        }

        /// <remarks><c>StateChanged</c> is invoked when the value gets changed.</remarks>
        public EmulationCPUState EmulationState
        {
            get => state;

            private set
            {
                var oldState = state;
                if(oldState == value)
                {
                    return;
                }
                state = value;
                if(oldState == EmulationCPUState.InReset)
                {
                    OnLeavingResetState();
                }
                StateChanged?.Invoke(this, oldState, value);
            }
        }

        public bool Clocked
        {
            get
            {
                return clocked;
            }

            set
            {
                this.Trace();

                // Write under `pauseLock`, which `Resume` holds while it checks `clocked`,
                // so that `Resume` cannot start the CPU before `OnUnhalt` has run.
                lock(pauseLock)
                {
                    if(value == clocked)
                    {
                        return;
                    }
                    clocked = value;

                    UpdateRequestedHaltedState();
                }
            }
        }

        public override bool IsHalted
        {
            get
            {
                return isHalted;
            }

            set
            {
                this.Trace();

                // Write under `pauseLock`, which `Resume` holds while it checks `IsHalted`,
                // so that `Resume` cannot start the CPU before `OnUnhalt` has run.
                lock(pauseLock)
                {
                    if(value == isHalted)
                    {
                        return;
                    }
                    isHalted = value;

                    UpdateRequestedHaltedState();
                }
            }
        }

        public override bool HasAnyHaltingCondition => base.HasAnyHaltingCondition || !Clocked || HaltedByDebugger;

        public bool OnPossessedThread
        {
            get
            {
                var cpuThreadLocal = cpuThread;
                return cpuThreadLocal != null && Thread.CurrentThread.ManagedThreadId == cpuThreadLocal.ManagedThreadId;
            }
        }

        public uint PerformanceInMips
        {
            get => performanceInMips.Value;
            set => performanceInMips.Value = value;
        }

        public virtual ulong SkipInstructions
        {
            get => skipInstructions;
            protected set => skipInstructions = value;
        }

        public string Model { get; }

        public ulong ElapsedCycles { get; private set; }

        public IEnumerable<BaseCPU> Clustered { get; }

        public IEnumerable<ICluster<BaseCPU>> Clusters { get; } = new List<ICluster<BaseCPU>>(0);

        public IBusController Bus => machine.SystemBus;

        public Endianess Endianness { get; }

        public CpuBitness Bitness => bitness;

        //The debug mode disables interrupt handling in the emulated CPU
        //Additionally, some instructions, suspending execution, until an interrupt arrives (e.g. HLT on x86 or WFI on ARM) are treated as NOP
        public virtual bool ShouldEnterDebugMode
        {
            get => shouldEnterDebugMode;
            set
            {
                if(value == true && !(DebuggerConnected && IsSingleStepMode))
                {
                    this.Log(LogLevel.Warning, "The debug mode now has no effect - connect a debugger, and switch to stepping mode.");
                }
                shouldEnterDebugMode = value;
            }
        }

        public virtual bool HaltedByDebugger
        {
            get => haltedByDebugger;
            set
            {
                this.Trace();
                if(value == haltedByDebugger)
                {
                    return;
                }
                haltedByDebugger = value;
                UpdateRequestedHaltedState();
            }
        }

        public abstract ulong ExecutedInstructions { get; }

        public abstract RegisterValue PC { get; set; }

        public abstract string Architecture { get; }

        public event Action<HaltArguments> Halted;

        /// <remarks>The arguments passed are: <c>StateChanged(cpu, oldState, newState)</c>.</remarks>
        public event Action<ICPU, EmulationCPUState, EmulationCPUState> StateChanged;

        protected static bool IsSingleStepBlocking => EmulationManager.Instance.CurrentEmulation.SingleStepBlocking;

        protected BaseCPU(uint id, string cpuType, IMachine machine, Endianess endianness, CpuBitness bitness = CpuBitness.Bits32)
            : base(id)
        {
            if(cpuType == null)
            {
                throw new ConstructionException("cpuType was null");
            }

            Endianness = endianness;
            PerformanceInMips = 100;
            this.Model = cpuType;
            this.machine = machine;
            this.bitness = bitness;
            isPaused = true;
            clocked = true;

            singleStepSynchronizer = new Synchronizer();
            EmulationManager.Instance.CurrentEmulation.SingleStepBlockingChanged += UpdateHaltedState;

            Clustered = new BaseCPU[] { this };
        }

        protected void ClearPauseWhileHalted()
        {
            lock(pauseLock)
            {
                if(isAborted || !isPausedRequested || !isHaltedRequested)
                {
                    return;
                }

                // Allow time to advance without leaving the halt or invoking OnResume.
                // Keep isPaused set so releasing the halt performs the actual resume.
                isPausedRequested = false;
                UpdateHaltedState(ignoreExecutionMode: false, fromPausedState: true);
            }
        }

        protected override bool UpdateHaltedState(bool ignoreExecutionMode = false, bool fromPausedState = false)
        {
            var shouldBeHalted = !isPausedRequested && (isHaltedRequested || (IsSingleStepMode && !IsSingleStepBlocking && !ignoreExecutionMode));

            if(shouldBeHalted == currentHaltedState)
            {
                return false;
            }

            lock(pauseLock)
            {
                this.Trace();
                currentHaltedState = shouldBeHalted;
                if(TimeHandle != null)
                {
                    this.Trace();
                    TimeHandle.DeferredEnabled = !shouldBeHalted;
                }
            }

            return true;
        }

        [Conditional("DEBUG")]
        protected void CheckCpuThreadId()
        {
            if(Thread.CurrentThread != cpuThread)
            {
                throw new ArgumentException(
                    string.Format("Method called from a wrong thread. Expected {0}, but got {1}",
                                  cpuThread.ManagedThreadId, Thread.CurrentThread.ManagedThreadId));
            }
        }

        protected void CheckIfOnSynchronizedThread()
        {
            if(Thread.CurrentThread.ManagedThreadId != cpuThread.ManagedThreadId)
            {
                this.Log(LogLevel.Warning, "An interrupt from the unsynchronized thread.");
            }
        }

        protected void StartCPUThread()
        {
            this.Trace();
            lock(pauseLock)
            {
                StartCPUThreadInner();
            }
        }

        protected virtual void UpdateRequestedHaltedState()
        {
            lock(pauseLock)
            {
                this.Trace();
                var value = isHalted || !clocked || haltedByDebugger;
                if(isHaltedRequested == value)
                {
                    return;
                }
                isHaltedRequested = value;

                if(isHaltedRequested)
                {
                    DoPause(new HaltArguments(HaltReason.Pause, this), checkPauseGuard: false);
                }
                else
                {
                    OnUnhalt();
                    if(!isPausedRequested)
                    {
                        Resume();
                    }
                }
            }
        }

        protected virtual void InnerPause(bool onCpuThread, bool checkPauseGuard)
        {
            RequestPause();

            if(!onCpuThread)
            {
                bool success = false;
                do
                {
                    const int startPauseDeadlockResolveTimeoutMs = 100;
                    TimeHandle.Interrupt(ref success, startPauseDeadlockResolveTimeoutMs);
                    if(!success)
                    {
                        /// We weren't able to interrupt the <see cref="TimeHandle"/>.
                        /// Check marker to distinguish a usual timeout from a deadlock.
                        if(pauseLockTimeHandleMarker)
                        {
                            /// We have a deadlock with other thread in <see cref="StartCPUThreadTimeHandle"/>.
                            /// Release <see cref="pauseLock"/> and try <see cref="TimeHandle.Interrupt"/> again later after the deadlock is resolved.
                            /// In rare cases we expect a deadlock as a result of starting and pausing cpu from different threads.
                            /// We use <see cref="Monitor.Pulse"/> on <see cref="pauseLock"/> only in <see cref="StartCPUThreadTimeHandle"/>
                            /// which is a verified case of the race between time source and Monitor thread.
                            /// Clear marker before releasing lock to select short path in <see cref="StartCPUThreadTimeHandle"/>.
                            pauseLockTimeHandleMarker = false;
                            Monitor.Wait(pauseLock);
                            /// We should get control back very soon due to short path in <see cref="StartCPUThreadTimeHandle"/>.
                            DebugHelper.Assert(pauseLockTimeHandleMarker);
                            pauseLockTimeHandleMarker = false;
                        }
                        else
                        {
                            /// We have a usual timeout. Try <see cref="TimeHandle.Interrupt"/> again.
                            /// Leave a warning here, as this may require special attention performance-wise.
                            this.Log(LogLevel.Warning, "Trying to stop CPU execution, but it is taking longer than expected...");
                        }
                    }
                }
                while(!success);
            }
        }

        protected virtual void Pause(HaltArguments haltArgs, bool checkPauseGuard)
        {
            lock(pauseLock)
            {
                if(isPausedRequested)
                {
                    return;
                }
                isPausedRequested = true;
                DoPause(haltArgs, checkPauseGuard);
            }
        }

        protected virtual void DoPause(HaltArguments haltArgs, bool checkPauseGuard)
        {
            UpdateHaltedState();
            if(isAborted || isPaused)
            {
                // cpu is already paused or aborted
                return;
            }

            lock(pauseLock)
            {
                // cpuThread can get null as a result of `InnerPause` call
                var cpuThreadCopy = cpuThread;
                var onCpuThread = (cpuThreadCopy != null && Thread.CurrentThread.ManagedThreadId == cpuThreadCopy.ManagedThreadId);

                InnerPause(onCpuThread, checkPauseGuard);

                if(!onCpuThread)
                {
                    singleStepSynchronizer.Enabled = false;
                    this.NoisyLog("Waiting for thread to pause.");
                    cpuThreadCopy?.Join();
                    this.NoisyLog("Paused.");
                }

                isPaused = true;
            }

            InvokeHalted(haltArgs);
        }

        protected void ReportProgress(ulong instructions)
        {
            if(instructions > 0)
            {
                instructionsLeftThisRound -= instructions;
                instructionsExecutedThisRound += instructions;
                // CPU is `executedResiduum` instructions ahead of the reported time and this value is smaller than the smallest positive possible amount to report,
                // so we report sum of currently executed/skipped instructions and residuum from previously reported progress.
                var cycles = instructions + executedResiduum;
                var intervalToReport = TimeInterval.FromCPUCycles(cycles, PerformanceInMips, out executedResiduum);
                ElapsedCycles += cycles;
                TimeHandle.ReportProgress(intervalToReport);
            }
        }

        protected virtual void OnLeavingResetState()
        {
            // Intentionally left blank.
        }

        protected override void OnResume()
        {
            if(EmulationState == EmulationCPUState.InReset)
            {
                EmulationState = EmulationCPUState.Running;
            }
            singleStepSynchronizer.Enabled = IsSingleStepMode;
            StartCPUThread();
        }

        protected override void OnPause()
        {
            Pause(new HaltArguments(HaltReason.Pause, this), checkPauseGuard: true);
        }

        protected virtual void OnUnhalt()
        {
        }

        protected virtual void RequestPause()
        {
            lock(pauseLock)
            {
                isPaused = true;
                this.Trace("Requesting pause");
                sleeper.Interrupt();
            }
        }

        protected virtual void DisposeInner(bool silent = false)
        {
            // Take a copy of the CPU thread because it will be cleared at the end of its body
            var cpuThreadCopy = cpuThread;
            disposing = true;
            if(!silent)
            {
                this.NoisyLog("About to dispose CPU.");
            }
            started = false;
            Pause(new HaltArguments(HaltReason.Abort, this), checkPauseGuard: false);
            singleStepSynchronizer.Enabled = false;
            // Interrupt any blocking operations on the CPU's TimeHandle to
            // prevent deadlocks when joining the CPU thread.
            var success = false;
            timeHandle?.Interrupt(ref success);
            cpuThreadCopy?.Join();
            EmulationManager.Instance.CurrentEmulation.SingleStepBlockingChanged -= UpdateHaltedState;
        }

        protected void InvokeHalted(HaltArguments arguments)
        {
            var halted = Halted;
            if(halted != null)
            {
                halted(arguments);
            }
        }

        protected virtual void CpuThreadBody()
        {
            var isLocked = false;
            try
            {
#if DEBUG
                using(this.TraceRegion("CPU loop"))
#endif
                using(var activityTracker = (DisposableWrapper)this.ObtainSinkActiveState())
                using(TimeDomainsManager.Instance.RegisterCurrentThread(() => new TimeStamp(TimeHandle.TotalElapsedTime, TimeHandle.TimeSource.Domain)))
                {
                    try
                    {
                    restart:
                        while(!isPaused && !isAborted)
                        {
                            var skipThisRound = false;
                            var singleStep = false;
                            // locking here is to ensure that execution mode does not change
                            // before calling `WaitForStepCommand` method
                            lock(singleStepSynchronizer.Guard)
                            {
                                singleStep = IsSingleStepMode;
                                if(singleStep)
                                {
                                    var stepResult = Synchronizer.StepResult.Disabled;
                                    // we become incactive as we wait for step command
                                    using(this.ObtainSinkInactiveState())
                                    {
                                        this.Log(LogLevel.Noisy, "Waiting for a step instruction (PC=0x{0:X8}).", PC.RawValue);
                                        InvokeHalted(new HaltArguments(HaltReason.Step, this));
                                        if(!singleStepSynchronizer.WaitForStepCommand(out stepResult))
                                        {
                                            this.Trace();
                                            continue;
                                        }
                                        this.Trace();
                                    }

                                    skipThisRound = stepResult == Synchronizer.StepResult.Delayed;

                                    // If the stepping cpu used all its time in current grant we need to
                                    // progress other cpus before we can make another step.
                                    // To do so we disable single step mode on blocking CPUs so that they
                                    // can catch up. We reenable it after they finish their time intervals.
                                    var emulation = EmulationManager.Instance.CurrentEmulation;
                                    var timeSource = (TimeSourceBase)TimeHandle.TimeSource;
                                    var steppingCpus = emulation.Machines
                                        .SelectMany(x => x.SystemBus.GetCPUs())
                                        .Where(cpu => cpu.ExecutionMode == ExecutionMode.SingleStep && cpu != this);
                                    if(stepResult == Synchronizer.StepResult.Granted && TimeHandle.FinishedTimeInterval)
                                    {
                                        foreach(var cpu in steppingCpus)
                                        {
                                            // It's safe to do cast here since all CPUs inherit from BaseCPU
                                            ((BaseCPU)cpu).ContinueAndEnterStepModeAfterFinishingTimeInterval();
                                        }
                                    }
                                    else if(stepResult == Synchronizer.StepResult.Granted && timeSource.ExecuteInSerial)
                                    {
                                        foreach(var cpu in steppingCpus)
                                        {
                                            // It's safe to do cast here since all CPUs inherit from BaseCPU
                                            ((BaseCPU)cpu).DelayStepCommand();
                                        }
                                    }
                                }
                            }

                            var cpuResult = CpuThreadBodyInner(singleStep, skipThisRound);

                            if(singleStep)
                            {
                                switch(cpuResult)
                                {
                                case CpuResult.NothingExecuted:
                                    break;
                                case CpuResult.MmuFault:
                                    this.Trace("Interrupting stepping due to the external MMU fault");
                                    singleStepSynchronizer.StepInterrupted();
                                    break;
                                default:
                                    this.Trace();
                                    singleStepSynchronizer.StepFinished();
                                    break;
                                }
                            }

                            if(enterStepModeAfterFinishingTimeInterval && TimeHandle.FinishedTimeInterval)
                            {
                                ExecutionMode = ExecutionMode.SingleStep;
                                enterStepModeAfterFinishingTimeInterval = false;
                            }
                        }

                        this.Trace();
                        lock(cpuThreadBodyLock)
                        {
                            if(dispatcherRestartRequested)
                            {
                                dispatcherRestartRequested = false;
                                this.Trace();
                                goto restart;
                            }

                            this.Trace();
                            // the `locker` is re-acquired here to
                            // make sure that dispose-related code of all usings
                            // is executed before setting `dispatcherThread` to
                            // null (what allows to start new dispatcher thread);
                            // otherwise there could be a race condition when
                            // new thread enters usings (e.g., activates sink side)
                            // and then the old one exits them (deactivating sink
                            // side as a result)
                            Monitor.Enter(cpuThreadBodyLock, ref isLocked);
                        }
                    }
                    catch(Exception)
                    {
                        // being here means we are in trouble anyway,
                        // so we don't have to care about the time framework
                        // protocol that much;
                        // without disabling activity tracker
                        // it will try to disable the time handle
                        // which might in turn crash with it's own
                        // exception (hiding the original one)
                        activityTracker.Disable();
                        throw;
                    }
                }
            }
            finally
            {
                cpuThread = null;
                if(isLocked)
                {
                    this.Trace();
                    Monitor.Exit(cpuThreadBodyLock);
                }
                this.Trace();
            }
        }

        protected virtual bool ExecutionFinished(ExecutionResult result)
        {
            return false;
        }

        protected CpuResult CpuThreadBodyInner(bool singleStep, bool skipThisRound = false)
        {
            // If the TimeHandle of this CPU is disabled the CPU thread will spin on this function
            // untill the handle becomes active again. To reduce the strain on the host CPU block
            // inside RequestTimeInterval and wait for the handle to become active before proceeding further.
            if(!TimeHandle.RequestTimeInterval(out var interval, blockWhileDisabled: true))
            {
                this.Trace();
                return CpuResult.NothingExecuted;
            }

            using(performanceInMips.Seal())
            {
                this.Trace($"CPU thread body running... granted {interval.Ticks} ticks");
                var mmuFaultThrown = false;
                var initialExecutedResiduum = executedResiduum;
                var initialTotalElapsedTime = TimeHandle.TotalElapsedTime;
                TimeInterval virtualTimeAhead;

                var instructionsToExecuteThisRound = interval.ToCPUCycles(PerformanceInMips, out ulong ticksResiduum);
                if(instructionsToExecuteThisRound <= executedResiduum)
                {
                    this.Trace("not enough time granted, reporting continue");
                    TimeHandle.ReportBackAndContinue(interval);
                    return CpuResult.NothingExecuted;
                }
                instructionsLeftThisRound = Math.Min(instructionsToExecuteThisRound - executedResiduum, singleStep ? 1 : ulong.MaxValue);
                instructionsExecutedThisRound = executedResiduum;

                var emulation = EmulationManager.Instance.CurrentEmulation;
                if(skipThisRound)
                {
                    instructionsLeftThisRound = 0;
                }

                while(!isPaused && !currentHaltedState && instructionsLeftThisRound > 0)
                {
                    this.Trace($"CPU thread body in progress; {instructionsLeftThisRound} instructions left...");

                    // this puts a limit on instructions to execute in one round
                    // and makes timers update independent of the current quantum
                    var toExecute = Math.Min(InstructionsToNearestLimit(), instructionsLeftThisRound);

                    if(skipInstructions > 0)
                    {
                        var amountOfInstructions = Math.Min(skipInstructions, toExecute);
                        this.Trace($"Skipping {amountOfInstructions} instructions");

                        toExecute -= amountOfInstructions;
                        skipInstructions -= amountOfInstructions;
                        SkippedInstructions += amountOfInstructions;
                        ReportProgress(amountOfInstructions);
                        // We have to update progress immidietely, as we could potentially
                        // call SyncTime during ExecuteInstructions
                    }

                    // set upper limit on instructions to execute to `int.MaxValue`
                    // as otherwise it would overflow further down in ExecuteInstructions
                    toExecute = Math.Min(toExecute, int.MaxValue);
                    var result = ExecutionResult.Ok;
                    if(toExecute > 0)
                    {
                        this.Trace($"Asking CPU to execute {toExecute} instructions");

                        result = ExecuteInstructions(toExecute, out var executed);
                        this.Trace($"CPU executed {executed} instructions and returned {result}");
                        machine.Profiler?.Log(new InstructionEntry(machine.SystemBus.GetCPUSlot(this), ExecutedInstructions));
                        ReportProgress(executed);
                    }
                    if(ExecutionFinished(result))
                    {
                        break;
                    }

                    if(result == ExecutionResult.WaitingForInterrupt)
                    {
                        if(!InDebugMode && !neverWaitForInterrupt)
                        {
                            this.Trace();
                            var instructionsToSkip = Math.Min(InstructionsToNearestLimit(), instructionsLeftThisRound);

                            virtualTimeAhead = machine.LocalTimeSource.ElapsedVirtualHostTimeDifference;
                            if(!machine.LocalTimeSource.AdvanceImmediately && virtualTimeAhead.Ticks > 0 && instructionsToSkip > 0)
                            {
                                // Don't fall behind realtime by sleeping
                                var intervalToSleep = TimeInterval.FromCPUCycles(instructionsToSkip, PerformanceInMips, out var cyclesResiduum).WithTicksMin(virtualTimeAhead.Ticks);
                                sleeper.Sleep(intervalToSleep.ToTimeSpan(out var nsResiduum), out var intervalSlept);
                                // If we have a CPU of less than 10 MIPS, it might be the case that the interval slept (which is in units of 100 ns)
                                // is less than 1 instruction. Just round up it in this case.
                                instructionsToSkip = Math.Max(TimeInterval.FromTimeSpan(intervalSlept, nsResiduum).ToCPUCycles(PerformanceInMips, out var _) + cyclesResiduum, 1);
                            }

                            ReportProgress(instructionsToSkip);
                        }
                    }
                    else if(result == ExecutionResult.ExternalMmuFault)
                    {
                        this.Trace(result.ToString());
                        mmuFaultThrown = true;
                        break;
                    }
                    else if(result == ExecutionResult.Aborted)
                    {
                        this.Trace(result.ToString());
                        isAborted = true;
                        machine.Abort();
                        break;
                    }
                    else if(result == ExecutionResult.Interrupted || result == ExecutionResult.StoppedAtWatchpoint)
                    {
                        this.Trace(result.ToString());
                        break;
                    }
                }

                // If AdvanceImmediately is not enabled, and virtual time has surpassed host time,
                // sleep to make up the difference.
                // However, if pause was requested, we want to exit as soon as possible without sleeping,
                // because it was requested from interactive context (e.g. "pause" monitor command).
                virtualTimeAhead = machine.LocalTimeSource.ElapsedVirtualHostTimeDifference;
                if(!machine.LocalTimeSource.AdvanceImmediately && virtualTimeAhead.Ticks > 0 && !isPaused)
                {
                    // Ignore the return value, if the sleep is interrupted we'll make up any extra
                    // remaining difference next time. Preserve the interrupt request so that if this
                    // extra sleep is interrupted due to a CPU pause, it will be picked up by the WFI
                    // handling above.
                    //
                    // Capped (unlike a naive sleep of the full backlog): if virtualTimeAhead has
                    // built up a large backlog (e.g. during a fast boot burst before the first WFI),
                    // sleeping it off in one uninterruptible call can block this CPU - and everything
                    // that depends on its time progress (bus peripherals included) - for minutes at a
                    // stretch. Capping forces the catch-up to happen over many short, bounded naps
                    // instead of one huge one, each followed by a normal ReportProgress/time-sync
                    // round trip, so dependents keep making progress while the backlog drains.
                    var cappedSleep = virtualTimeAhead.WithTicksMin(MaxRealtimeCatchUpSleep.Ticks);
                    sleeper.Sleep(cappedSleep.ToTimeSpan(), out var _, preserveInterruptRequest: true);
                }

                this.Trace("CPU thread body finished");

                if(isAborted)
                {
                    this.Trace("aborted, reporting continue");
                    TimeHandle.ReportBackAndContinue(TimeInterval.Empty);
                    executedResiduum = 0;
                    EmulationState = EmulationCPUState.Aborted;
                    return CpuResult.Aborted;
                }
                else if(currentHaltedState)
                {
                    this.Trace("halted, reporting continue");
                    TimeHandle.ReportBackAndContinue(TimeInterval.Empty);
                    executedResiduum = 0;
                }
                else
                {
                    var instructionsLeft = instructionsToExecuteThisRound - instructionsExecutedThisRound;
                    // instructionsExecutedThisRound = reportedInstructions + executedResiduum
                    // reportedInstructions + executedResiduum + instructionsLeft = instructionsToExecuteThisRound
                    // reportedInstructions is divisible by instructionsPerTick and instructionsToExecuteThisRound is divisible by instructionsPerTick
                    // so instructionsLeft + executedResiduum is divisible by instructionsPerTick and residuum is 0
                    var timeLeft = TimeInterval.FromCPUCycles(instructionsLeft + executedResiduum, PerformanceInMips, out var residuum) + TimeInterval.FromMicroseconds(ticksResiduum);
                    DebugHelper.Assert(residuum == 0);
                    if(instructionsLeft > 0)
                    {
                        this.Trace("reporting break");
                        TimeHandle.ReportBackAndBreak(timeLeft);
                    }
                    else
                    {
                        DebugHelper.Assert(executedResiduum == 0);
                        // executedResiduum < instructionsPerTick so timeLeft is 0 + ticksResiduum
                        this.Trace("finished, reporting continue");
                        TimeHandle.ReportBackAndContinue(timeLeft);
                    }
                }

                if(mmuFaultThrown)
                {
                    return CpuResult.MmuFault;
                }
                else if(executedResiduum == initialExecutedResiduum && TimeHandle.TotalElapsedTime == initialTotalElapsedTime)
                {
                    return CpuResult.NothingExecuted;
                }
                return CpuResult.ExecutedInstructions;
            }
        }

        protected bool InDebugMode => DebuggerConnected && ShouldEnterDebugMode && IsSingleStepMode;

        protected bool IsSingleStepMode => executionMode == ExecutionMode.SingleStep;

        protected bool shouldEnterDebugMode;
        protected bool neverWaitForInterrupt;
        protected bool dispatcherRestartRequested;
        protected bool clocked;
        protected bool isHalted;
        protected bool haltedByDebugger;
        protected bool isHaltedRequested;
        protected bool currentHaltedState;

        [Transient]
        protected ExecutionMode executionMode;

        [Transient]
        protected bool disposing;
        protected readonly IMachine machine;
        protected readonly CpuBitness bitness;

        [Constructor]
        protected readonly Synchronizer singleStepSynchronizer;

        protected readonly Sleeper sleeper = new Sleeper();

        private ulong InstructionsToNearestLimit()
        {
            var nearestLimitIn = ((BaseClockSource)machine.ClockSource).NearestLimitIn;
            var instructionsToNearestLimit = nearestLimitIn.ToCPUCycles(PerformanceInMips, out var unused);
            // the limit must be reached or surpassed for limit's owner to execute
            if(instructionsToNearestLimit <= executedResiduum)
            {
                return 1;
            }
            instructionsToNearestLimit -= executedResiduum;
            if(instructionsToNearestLimit != ulong.MaxValue && (nearestLimitIn.Ticks == 0 || unused > 0))
            {
                // we must check for `ulong.MaxValue` as otherwise it would overflow
                instructionsToNearestLimit++;
            }
            return instructionsToNearestLimit;
        }

        private void SetPCFromEntryPoint(ulong entryPoint)
        {
            var what = machine.SystemBus.WhatIsAt(entryPoint, this);
            if(what != null)
            {
                if(((what.Peripheral as IMemory) == null) && ((what.Peripheral as Redirector) != null))
                {
                    var redirector = what.Peripheral as Redirector;
                    var newValue = redirector.TranslateAbsolute(entryPoint);
                    this.Log(LogLevel.Info, "Fixing PC address from 0x{0:X} to 0x{1:X}", entryPoint, newValue);
                    entryPoint = newValue;
                }
            }
            PC = entryPoint;
        }

        // For use as an event callback to allow unregistering.
        private void UpdateHaltedState()
        {
            UpdateHaltedState(ignoreExecutionMode: false);
        }

        private void StartCPUThreadTimeHandle()
        {
            this.Trace();
            pauseLockTimeHandleMarker = true;
            lock(pauseLock)
            {
                if(!pauseLockTimeHandleMarker)
                {
                    /// Marker value got changed by other thread in <see cref="InnerPause"/>.
                    /// We escaped from a deadlock and we are going to be interrupted by <see cref="TimeHandle.Interrupt"/>.
                    /// It means there is a race between starting and pausing cpu from different threads.
                    /// We allow pausing to win in such case because pausing cpu is more "explicit" operation
                    /// than starting cpu as part of <see cref="TimeHandle.StartRequested"/>.
                    /// We were allowed to enter this critical region guarded by <see cref="pauseLock"/> due to special circumstances
                    /// despite <see cref="pauseLock"/> having previously been held by <see cref="Pause"/> + <see cref="InnerPause"/>.
                    /// Signal that we escaped deadlock condition and return control to the other thread waiting in <see cref="InnerPause"/>.
                    pauseLockTimeHandleMarker = true;
                    Monitor.Pulse(pauseLock);
                    return;
                }
                pauseLockTimeHandleMarker = false; // clear marker
                StartCPUThreadInner();
            }
        }

        private void StartCPUThreadInner()
        {
            lock(cpuThreadBodyLock)
            {
                if(isAborted)
                {
                    return;
                }
                if(cpuThread == null)
                {
                    this.Trace();
                    cpuThread = new Thread(CpuThreadBody)
                    {
                        IsBackground = true,
                        Name = this.GetCPUThreadName(machine)
                    };
                    cpuThread.Start();
                }
                else
                {
                    this.Trace();
                    dispatcherRestartRequested = true;
                }
            }
        }

        private ulong skipInstructions;

        [Transient]
        private volatile bool pauseLockTimeHandleMarker;

        [Transient]
        private Thread cpuThread;

        private EmulationCPUState state = EmulationCPUState.InReset;
        private TimeHandle timeHandle;

        private ulong executedResiduum;
        private ulong instructionsLeftThisRound;
        private ulong instructionsExecutedThisRound;
        private bool enterStepModeAfterFinishingTimeInterval;
        private readonly SealableValue<uint> performanceInMips = new SealableValue<uint>();

        private readonly object cpuThreadBodyLock = new object();

        protected class RegisterAttribute : Attribute
        {
        }

        protected enum CpuResult
        {
            ExecutedInstructions = 0,
            NothingExecuted = 1,
            MmuFault = 2,
            Aborted = 3,
        }
    }
}
