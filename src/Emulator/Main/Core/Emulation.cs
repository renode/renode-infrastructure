//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Antmicro.Migrant;
using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Collections;

namespace Antmicro.Renode.Core
{
    public class Emulation : IDisposable
    {
        public Emulation()
        {
            MasterTimeSource = new MasterTimeSource();
            HostMachine = new HostMachine();
            MACRepository = new MACRepository();
            ExternalsManager = new ExternalsManager();
            ExternalsManager.AddExternal(HostMachine, HostMachine.HostMachineName);
            Connector = new Connector();
            FileFetcher = new CachingFileFetcher();
            CurrentLogger = Logger.GetLogger();
            randomGenerator = new Lazy<PseudorandomNumberGenerator>(() => new PseudorandomNumberGenerator());
            nameCache = new LRUCache<object, Tuple<string, string>>(NameCacheSize);
            peripheralToMachineCache = new LRUCache<IPeripheral, IMachine>(PeripheralToMachineCacheSize);
            SubscribeToNameChanges();

            machs = new FastReadConcurrentTwoWayDictionary<string, IMachine>();
            machs.ItemAdded += (name, machine) =>
            {
                machine.StateChanged += OnMachineStateChanged;
                machine.PeripheralsChanged += (m, e) =>
                {
                    if(e.Operation != PeripheralsChangedEventArgs.PeripheralChangeType.Addition)
                    {
                        nameCache.Invalidate();
                        peripheralToMachineCache.Invalidate();
                    }
                };

                OnMachineAdded(machine);
            };

            machs.ItemRemoved += (name, machine) =>
            {
                machine.StateChanged -= OnMachineStateChanged;
                nameCache.Invalidate();
                peripheralToMachineCache.Invalidate();

                OnMachineRemoved(machine);
            };
            BackendManager = new BackendManager();
            BlobManager = new BlobManager();
            theBag = new Dictionary<string, object>();
            SnapshotTracker = new SnapshotTracker();
            AutoSnapshotCreator = new AutoSnapshotCreator();
        }

        public IDisposable ObtainSafeState()
        {
            // check if we are on a safe thread that executes sync phase
            if(MasterTimeSource.IsOnSyncPhaseThread)
            {
                return null;
            }

            return ObtainPausedState();
        }

        public IDisposable ObtainPausedState()
        {
            return new PausedState(this);
        }

        public void PauseAll()
        {
            lock(disposedLock)
            {
                if(disposed)
                {
                    // Its guaranteed that the emulation is already paused
                    return;
                }

                lock(isPausingLock) // See IsStarted comment about this lock
                {
                    isPausing = true;
                }
                try
                {
                    lock(machLock)
                    {
                        MasterTimeSource.Stop();
                        Array.ForEach(machs.Rights, x => x.Pause());
                        ExternalsManager.Pause();
                        IsStarted = false;
                    }
                }
                finally
                {
                    lock(isPausingLock)
                    {
                        isPausing = false;
                    }
                }
            }
        }

        public void StartAll()
        {
            lock(machLock)
            {
                InnerStartAll();
                MasterTimeSource.Start();
                IsStarted = true;
            }

            System.Threading.Thread.Sleep(100);
        }

        public void RunToNearestSyncPoint()
        {
            lock(disposedLock)
            {
                if(disposed)
                {
                    throw new RecoverableException("Can't start emulation while disposing");
                }
                if(IsStarted)
                {
                    throw new RecoverableException("This action is not available when emulation is already started");
                }

                InnerStartAll();
            }
            MasterTimeSource.Run();
            PauseAll();
        }

        public void RunUntil(TimeInterval targetTimestamp)
        {
            var elapsedTime = MasterTimeSource.ElapsedVirtualTime;
            lock(disposedLock)
            {
                if(disposed)
                {
                    throw new RecoverableException("Can't start emulation while disposing");
                }
                if(IsStarted)
                {
                    throw new RecoverableException("This action is not available when emulation is already started");
                }

                if(elapsedTime == targetTimestamp)
                {
                    return;
                }

                if(elapsedTime > targetTimestamp)
                {
                    Logger.Log(LogLevel.Warning, "Given timestamp '{0}' is from the past. Current elapsed virtual time is {1}", targetTimestamp, elapsedTime);
                    return;
                }

                InnerStartAll();
            }
            MasterTimeSource.RunFor(targetTimestamp - elapsedTime);
            PauseAll();
        }

        public void RunFor(TimeInterval period)
        {
            lock(disposedLock)
            {
                if(disposed)
                {
                    throw new RecoverableException("Can't start emulation while disposing");
                }
                if(IsStarted)
                {
                    throw new RecoverableException("This action is not available when emulation is already started");
                }
                InnerStartAll();
            }
            MasterTimeSource.RunFor(period);
            PauseAll();
        }

        public void SynchroniseQuantum()
        {
            lock(disposedLock)
            {
                if(disposed)
                {
                    throw new RecoverableException("Can't synchronise while disposing");
                }
            }
            MasterTimeSource.SynchroniseQuantum();
        }

        public int GetSeed()
        {
            return RandomGenerator.GetCurrentSeed();
        }

        public void SetSeed(int seed)
        {
            RandomGenerator.ResetSeed(seed);
        }

        public bool TryAddMachine(IMachine machine, string name)
        {
            lock(machLock)
            {
                if(string.IsNullOrEmpty(name))
                {
                    name = GetNextMachineName(machine.Platform);
                }
                else if(machs.ExistsEither(name, machine))
                {
                    return false;
                }

                machs.Add(name, machine);

                if(machine.LocalTimeSource is ITimeSink machineTimeSink)
                {
                    MasterTimeSource.RegisterSink(machineTimeSink);
                }
                else
                {
                    machine.LocalTimeSource = MasterTimeSource;
                }

                return true;
            }
        }

        public string GetNextMachineName(Platform platform, HashSet<string> reserved = null)
        {
            lock(machLock)
            {
                string name;
                var counter = 0;
                do
                {
                    name = string.Format("{0}-{1}", platform != null ? platform.Name : Machine.MachineKeyword, counter);
                    counter++;
                }
                while(machs.Exists(name) || (reserved != null && reserved.Contains(name)));

                return name;
            }
        }

        public bool TryGetMachineByName(string name, out IMachine machine)
        {
            return machs.TryGetValue(name, out machine);
        }

        /// <summary>
        /// Adds the machine to emulation.
        /// </summary>
        /// <param name='machine'>
        /// Machine to add.
        /// </param>
        /// <param name='name'>
        /// Name of the machine. If null or empty (as default), the name is automatically given.
        /// </param>
        public void AddMachine(IMachine machine, string name = "")
        {
            if(!TryAddMachine(machine, name))
            {
                throw new RecoverableException("Given machine is already added or name is already taken.");
            }
        }

        public bool TryGetExecutionContext(out IMachine machine, out ICPU cpu)
        {
            foreach(var m in Machines)
            {
                if(m.TryGetCurrentCPU(out cpu))
                {
                    machine = m;
                    return true;
                }
            }

            machine = null;
            cpu = null;
            return false;
        }

        public void SetNameForMachine(string name, IMachine machine)
        {
            // TODO: locking issues
            IMachine oldMachine;
            machs.TryRemove(name, out oldMachine);

            AddMachine(machine, name);

            var machineExchanged = MachineExchanged;
            if(machineExchanged != null)
            {
                machineExchanged(oldMachine, machine);
            }

            (oldMachine as IDisposable)?.Dispose();
        }

        public void RemoveMachine(IMachine machine)
        {
            machs.Remove(machine);
            (machine as IDisposable)?.Dispose();
        }

        public bool TryGetMachineName(IMachine machine, out string name)
        {
            return machs.TryGetValue(machine, out name);
        }

        public bool TryGetMachine(string key, out IMachine machine)
        {
            return machs.TryGetValue(key, out machine);
        }

        public bool TryRemoveMachine(string name)
        {
            IMachine machine;
            var result = machs.TryRemove(name, out machine);
            if(result)
            {
                (machine as IDisposable)?.Dispose();
            }
            return result;
        }

        public bool TryGetMachineForPeripheral(IPeripheral p, out IMachine machine)
        {
            if(peripheralToMachineCache.TryGetValue(p, out machine))
            {
                return true;
            }

            foreach(var candidate in Machines)
            {
                var candidateAsMachine = candidate;
                if(candidateAsMachine != null && candidateAsMachine.IsRegistered(p))
                {
                    machine = candidateAsMachine;
                    peripheralToMachineCache.Add(p, machine);
                    return true;
                }
            }

            machine = null;
            return false;
        }

        public bool TryGetEmulationElementName(object obj, out string name)
        {
            string localName, localContainerName;
            var result = TryGetEmulationElementName(obj, out localName, out localContainerName);
            name = (localContainerName != null) ? string.Format("{0}:{1}", localContainerName, localName) : localName;
            return result;
        }

        public bool TryGetEmulationElementName(object obj, out string name, out string containerName)
        {
            if(obj == null)
            {
                name = null;
                containerName = null;
                return false;
            }

            Tuple<string, string> result;
            if(nameCache.TryGetValue(obj, out result))
            {
                name = result.Item1;
                containerName = result.Item2;
                return true;
            }

            containerName = null;
            var objAsIPeripheral = obj as IPeripheral;
            if(objAsIPeripheral != null)
            {
                IMachine machine;
                string machName;

                if(TryGetMachineForPeripheral(objAsIPeripheral, out machine) && TryGetMachineName(machine, out machName))
                {
                    containerName = machName;
                    if(Misc.IsPythonObject(obj))
                    {
                        name = Misc.GetPythonName(obj);
                    }
                    else
                    {
                        if(!machine.TryGetAnyName(objAsIPeripheral, out name))
                        {
                            name = Machine.UnnamedPeripheral;
                        }
                    }
                    nameCache.Add(obj, Tuple.Create(name, containerName));
                    return true;
                }
            }
            var objAsMachine = obj as Machine;
            if(objAsMachine != null)
            {
                if(EmulationManager.Instance.CurrentEmulation.TryGetMachineName(objAsMachine, out name))
                {
                    nameCache.Add(obj, Tuple.Create(name, containerName));
                    return true;
                }
            }
            var objAsIExternal = obj as IExternal;
            if(objAsIExternal != null)
            {
                if(ExternalsManager.TryGetName(objAsIExternal, out name))
                {
                    nameCache.Add(obj, Tuple.Create(name, containerName));
                    return true;
                }
            }

            var objAsIHostMachineElement = obj as IHostMachineElement;
            if(objAsIHostMachineElement != null)
            {
                if(HostMachine.TryGetName(objAsIHostMachineElement, out name))
                {
                    containerName = HostMachine.HostMachineName;
                    nameCache.Add(obj, Tuple.Create(name, containerName));
                    return true;
                }
            }

            name = null;
            return false;
        }

        public bool TryGetEmulationElementByName(string name, object context, out IEmulationElement element)
        {
            if(name == null)
            {
                element = null;
                return false;
            }
            var machineContext = context as Machine;
            if(machineContext != null)
            {
                IPeripheral outputPeripheral;
                if((machineContext.TryGetByName(name, out outputPeripheral) || machineContext.TryGetByName(string.Format("sysbus.{0}", name), out outputPeripheral)))
                {
                    element = outputPeripheral;
                    return true;
                }
            }

            IMachine machine;
            if(TryGetMachineByName(name, out machine))
            {
                element = machine;
                return true;
            }

            IExternal external;
            if(ExternalsManager.TryGetByName(name, out external))
            {
                element = external;
                return true;
            }

            IHostMachineElement hostMachineElement;
            if(name.StartsWith(string.Format("{0}.", HostMachine.HostMachineName))
                && HostMachine.TryGetByName(name.Substring(HostMachine.HostMachineName.Length + 1), out hostMachineElement))
            {
                element = hostMachineElement;
                return true;
            }

            element = null;
            return false;
        }

        public IEnumerable<T> GetEmulationElementsOfType<T>()
        {
            return GetEmulationElementsOfType(typeof(T)).Cast<T>();
        }

        public IEnumerable<IEmulationElement> GetEmulationElementsOfType(Type type)
        {
            return GetEmulationElements().Where(type.IsInstanceOfType);
        }

        public IEnumerable<IEmulationElement> GetEmulationElements()
        {
            var elements = Machines.Cast<IEmulationElement>();

            foreach(var machine in Machines)
            {
                elements = elements.Concat(machine.GetPeripheralsOfType(typeof(IEmulationElement)));
            }
            elements = elements.Concat(ExternalsManager.GetExternalsOfType<IExternal>().Cast<IEmulationElement>());
            elements = elements.Concat(HostMachine.GetOfType<IHostMachineElement>().Cast<IEmulationElement>());

            return elements;
        }

        public void Dispose()
        {
            bool alreadyDisposed;
            lock(disposedLock)
            {
                alreadyDisposed = disposed;
                PauseAll();
                disposed = true;
            }

            if(!alreadyDisposed)
            {
                FileFetcher.CancelDownload();
                lock(machLock)
                {
                    // dispose externals before machines;
                    // some externals, e.g. execution tracer,
                    // require access to peripherals when operating
                    ExternalsManager.ClearEarlyDisposable();
                    BackendManager.Dispose();
                    Array.ForEach(machs.Rights, x => (x as IDisposable)?.Dispose());
                    MasterTimeSource.Dispose();
                    machs.Dispose();
                    ExternalsManager.Clear();
                    CurrentLogger.Dispose();
                    FileFetcher.Dispose();
                    if(randomGenerator.IsValueCreated)
                    {
                        randomGenerator.Value.Dispose();
                    }
                }
            }
        }

        public void AddOrUpdateInBag<T>(string name, T value) where T : class
        {
            lock(theBag)
            {
                theBag[name] = value;
            }
        }

        public void TryRemoveFromBag(string name)
        {
            lock(theBag)
            {
                if(theBag.ContainsKey(name))
                {
                    theBag.Remove(name);
                }
            }
        }

        public bool TryGetFromBag<T>(string name, out T value) where T : class
        {
            lock(theBag)
            {
                if(theBag.ContainsKey(name))
                {
                    value = theBag[name] as T;
                    if(value != null)
                    {
                        return true;
                    }
                }
                value = null;
                return false;
            }
        }

        public void RemoveMachine(string name)
        {
            if(!TryRemoveMachine(name))
            {
                throw new ArgumentException(string.Format("Given machine '{0}' does not exists.", name));
            }
        }

        public AutoResetEvent GetStartedStateChangedEvent(bool requiredStartedState, bool waitForTransition = true)
        {
            var evt = new AutoResetEvent(false);
            lock(machLock)
            {
                if(IsStarted == requiredStartedState && !waitForTransition)
                {
                    evt.Set();
                    return evt;
                }

                Action<Emulation, bool> startedChanged = null;
                startedChanged = (e, started) =>
                {
                    if(started == requiredStartedState)
                    {
                        e.IsStartedChanged -= startedChanged;
                        evt.Set();
                    }
                };

                IsStartedChanged += startedChanged;
                return evt;
            }
        }

        public PseudorandomNumberGenerator RandomGenerator
        {
            get
            {
                return randomGenerator.Value;
            }
        }

        public bool SingleStepBlocking
        {
            get => singleStepBlocking;
            set
            {
                if(singleStepBlocking == value)
                {
                    return;
                }
                singleStepBlocking = value;
                SingleStepBlockingChanged?.Invoke();
            }
        }

        public EmulationMode Mode
        {
            get => mode;

            set
            {
                lock(machLock)
                {
                    if(mode != EmulationMode.SynchronizedIO)
                    {
                        var machine = machs.Rights.FirstOrDefault(m => m.HasPlayer || m.HasRecorder);
                        if(machine != null)
                        {
                            throw new RecoverableException($"Could not set the new emulation mode because an event player/recorder is active for machine {machs[machine]}");
                        }
                    }
                    mode = value;
                }
            }
        }

        public bool IsStarted
        {
            get
            {
                /* A call to PauseAll() holds machLock while stopping master time source. The stop
                 * procedure blocks while master time source dispatcher thread waits for CPU
                 * threads. So if a CPU thread is using IsStarted getter, it would be blocked by
                 * machLock that would never be released because this CPU threads is waited to
                 * report.
                 * To avoid such deadlock, isPausing is used to shortcut the decision and return
                 * without needing machLock (if a pause is in progress, the machine will be paused).
                 * To avoid a race condition where isPausing value is set to true between the
                 * if(isPausing) test and the lock(machLock) locking, isPausing must be guarded by
                 * another lock to make this test & lock atomic.
                 */
                lock(isPausingLock)
                {
                    if(isPausing)
                    {
                        return false;
                    }
                    lock(machLock)
                    {
                        return isStarted;
                    }
                }
            }

            private set
            {
                if(!Monitor.IsEntered(machLock))
                {
                    throw new SynchronizationLockException("IsStarted must be set while holding machLock");
                }

                if(isStarted == value)
                {
                    return;
                }

                isStarted = value;
                IsStartedChanged?.Invoke(this, value);
            }
        }

        public IEnumerable<string> Names
        {
            get { return machs.Lefts; }
        }

        public IEnumerable<IMachine> Machines
        {
            get { return machs.Rights; }
        }

        public int MachinesCount
        {
            get { return machs.Count; }
        }

        public HostMachine HostMachine { get; private set; }

        public MACRepository MACRepository { get; private set; }

        public Connector Connector { get; private set; }

        public ExternalsManager ExternalsManager { get; private set; }

        public CachingFileFetcher FileFetcher
        {
            get { return fileFetcher; }
            set { fileFetcher = value; }
        }

        public bool AllMachinesStarted
        {
            get { lock(machLock) { return machs.Rights.All(x => !x.IsPaused); } }
        }

        public ILogger CurrentLogger { get; private set; }

        public bool AnyMachineStarted
        {
            get { lock(machLock) { return machs.Rights.Any(x => !x.IsPaused); } }
        }

        public MasterTimeSource MasterTimeSource { get; private set; }

        public BackendManager BackendManager { get; private set; }

        public SnapshotTracker SnapshotTracker { get; }

        public BlobManager BlobManager { get; set; }

        public AutoSnapshotCreator AutoSnapshotCreator { get; }

        public bool ReverseExecutionEnabled { get; set; }

        [field: Transient]
        public event Action<IMachine, MachineStateChangedEventArgs> MachineStateChanged;

        [field: Transient]
        public event Action<IMachine, IMachine> MachineExchanged;

        [field: Transient]
        public event Action<Emulation, bool> IsStartedChanged;

        public event Action SingleStepBlockingChanged;

        [field: Transient]
        public event Action<IMachine> MachineAdded;

        [field: Transient]
        public event Action<IMachine> MachineRemoved;

        [PostDeserialization]
        private void AfterDeserialization()
        {
            // recreate events
            SubscribeToNameChanges();
            foreach(var mach in machs.Rights)
            {
                mach.StateChanged += OnMachineStateChanged;
            }
            singleStepBlocking = true;
        }

        private void SubscribeToNameChanges()
        {
            ExternalsManager.ExternalsChanged += _ => nameCache.Invalidate();
            HostMachine.ContentChanged += nameCache.Invalidate;
        }

        private void OnMachineStateChanged(IMachine machine, MachineStateChangedEventArgs ea)
        {
            var msc = MachineStateChanged;
            if(msc != null)
            {
                msc(machine, ea);
            }
        }

        private void OnMachineAdded(IMachine machine)
        {
            var ma = MachineAdded;
            if(ma != null)
            {
                ma(machine);
            }
        }

        private void OnMachineRemoved(IMachine machine)
        {
            var mr = MachineRemoved;
            if(mr != null)
            {
                mr(machine);
            }
        }

        private void InnerStartAll()
        {
            //ToList cast is a precaution for a situation where the list of machines changes
            //during start up procedure. It might happen on rare occasions. E.g. when a script loads them, and user
            //hits the pause button.
            //Otherwise it would crash.
            ExternalsManager.Start();
            foreach(var machine in Machines.ToList())
            {
                machine.Start();
            }
        }

        [Constructor]
        private CachingFileFetcher fileFetcher;

        // Do not access this field directly, use the IsStarted property setter
        [Transient]
        private bool isStarted;

        [Transient]
        private bool isPausing = false;

        [Transient]
        private bool disposed;

        [field: Transient]
        private bool singleStepBlocking = true;

        private EmulationMode mode;

        private readonly object machLock = new object();
        private readonly object disposedLock = new object();
        private readonly object isPausingLock = new object();

        public IMachine this[String key]
        {
            get { return machs[key]; }
        }

        public String this[IMachine machine]
        {
            get { return machs[machine]; }
        }

        [Constructor(NameCacheSize)]
        private readonly LRUCache<object, Tuple<string, string>> nameCache;

        [Constructor(PeripheralToMachineCacheSize)]
        private readonly LRUCache<IPeripheral, IMachine> peripheralToMachineCache;

        private readonly Lazy<PseudorandomNumberGenerator> randomGenerator;
        private readonly Dictionary<string, object> theBag;
        private readonly FastReadConcurrentTwoWayDictionary<string, IMachine> machs;

        private const int NameCacheSize = 100;
        private const int PeripheralToMachineCacheSize = 100;

        public enum EmulationMode
        {
            SynchronizedIO,
            SynchronizedTimers
        }

        private class PausedState : IDisposable
        {
            public PausedState(Emulation emulation)
            {
                wasStarted = emulation.IsStarted;
                this.emulation = emulation;

                if(wasStarted)
                {
                    emulation.MasterTimeSource.Stop();
                    machineStates = emulation.Machines.Select(x => x.ObtainPausedState()).ToArray();
                    emulation.ExternalsManager.Pause();
                }
            }

            public void Dispose()
            {
                if(!wasStarted)
                {
                    return;
                }

                emulation.MasterTimeSource.Start();
                foreach(var state in machineStates)
                {
                    state.Dispose();
                }
                emulation.ExternalsManager.Start();
            }

            private readonly IDisposable[] machineStates;
            private readonly Emulation emulation;
            private readonly bool wasStarted;
        }
    }
}
