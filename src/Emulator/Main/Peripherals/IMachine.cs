//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2023 Western Digital Corporation
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.EventRecording;
using Antmicro.Renode.Logging.Profiling;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.GDB;

namespace Antmicro.Renode.Core
{
    public interface IMachine : IEmulationElement, IIdentifiable, IHaltable
    {
        void AddUserStateHook(Func<string, bool> predicate, Action<string> hook);

        void AppendDirtyAddresses(TranslationCPU cpu, long[] addresses);

        void AttachGPIO(IPeripheral source, int sourceNumber, IGPIOReceiver destination, int destinationNumber, int? localReceiverNumber = null);

        void AttachGPIO(IPeripheral source, IGPIOReceiver destination, int destinationNumber, int? localReceiverNumber = null);

        void AttachGPIO(IPeripheral source, string connectorName, IGPIOReceiver destination, int destinationNumber, int? localReceiverNumber = null);

        void CheckRecorderPlayer();

        void EnableGdbLogging(int port, bool enabled);

        void EnableProfiler(string outputPath = null);

        IEnumerable<string> GetAllNames();

        string GetAnyNameOrTypeName(IPeripheral peripheral);

        IEnumerable<IPeripheral> GetChildrenPeripherals(IPeripheral peripheral);

        string[,] GetClockSourceInfo();

        string GetLocalName(IPeripheral peripheral);

        long[] GetNewDirtyAddressesForCore(TranslationCPU cpu);

        IEnumerable<IPeripheral> GetParentPeripherals(IPeripheral peripheral);

        IEnumerable<IRegistrationPoint> GetPeripheralRegistrationPoints(IPeripheral parentPeripheral, IPeripheral childPeripheral);

        IEnumerable<T> GetPeripheralsOfType<T>();

        IEnumerable<IPeripheral> GetPeripheralsOfType(Type t);

        IEnumerable<PeripheralTreeEntry> GetRegisteredPeripherals();

        IBusController GetBusControllerByName(string name);

        IBusController GetSystemBus(IPeripheral peripheral);

        void HandleTimeDomainEvent<T>(Action<T> handler, T handlerArgument, TimeStamp eventTime, Action postAction = null);

        void HandleTimeDomainEvent<T1, T2>(Action<T1, T2> handler, T1 handlerArgument1, T2 handlerArgument2, TimeStamp eventTime, Action postAction = null);

        void HandleTimeDomainEvent<T>(Action<T> handler, T handlerArgument, bool timeDomainInternalEvent);

        void HandleTimeDomainEvent<T1, T2>(Action<T1, T2> handler, T1 handlerArgument1, T2 handlerArgument2, bool timeDomainInternalEvent);

        void HandleTimeProgress(TimeInterval diff);

        bool IsRegistered(IPeripheral peripheral);

        IManagedThread ObtainManagedThread(Action action, uint frequency, string name = "managed thread", IEmulationElement owner = null, Func<bool> stopCondition = null);

        IManagedThread ObtainManagedThread(Action action, TimeInterval period, string name = "managed thread", IEmulationElement owner = null, Func<bool> stopCondition = null);

        IDisposable ObtainPausedState(bool internalPause = false);

        void Pause();

        void PauseAndRequestEmulationPause(bool precise = false);

        void PlayFrom(ReadFilePath fileName);

        void PostCreationActions();

        void RecordTo(string fileName, RecordingBehaviour recordingBehaviour);

        void RegisterAsAChildOf(IPeripheral peripheralParent, IPeripheral peripheralChild, IRegistrationPoint registrationPoint);

        void RegisterBusController(IPeripheral peripheral, IBusController controller);

        void RequestReset();

        void RequestResetInSafeState(Action postReset = null, ICollection<IPeripheral> unresetable = null, bool runRegisteredResetEvents = false);

        void Reset();

        void ScheduleAction(TimeInterval delay, Action<TimeInterval> action, string name = null);

        void SetLocalName(IPeripheral peripheral, string name);

        void Start();

        void StartGdbServer(int port, bool autostartEmulation = true, string cpuCluster = "");

        void StartGdbServer(int port, bool autostartEmulation, ICluster<ICpuSupportingGdb> cpu);

        void StartGdbServer(SocketServerProvider terminal, IEnumerable<string> cpuNames = null);

        void StopGdbServer(int? port = null);

        void StartMultiprocessGdbServer(int port, List<ICluster<ICpuSupportingGdb>> clusters, bool autostartEmulation = true);

        bool AttachConnectionAcceptedListenerToGdbStub(int port, Action<System.IO.Stream> listener);

        bool DetachConnectionAcceptedListenerFromGdbStub(int port, Action<System.IO.Stream> listener);

        bool IsGdbConnectedToServer(int port);

        string ToString();

        bool TryGetAnyName(IPeripheral peripheral, out string name);

        bool TryGetBusController(IPeripheral peripheral, out IBusController controller);

        bool TryGetCurrentCPU(out ICPU cpu);

        bool TryGetByName<T>(string name, out T peripheral, out string longestMatch) where T : class, IPeripheral;

        bool TryGetByName<T>(string name, out T peripheral) where T : class, IPeripheral;

        bool TryGetLocalName(IPeripheral peripheral, out string name);

        bool TryRestartTranslationBlockOnCurrentCpu(bool quiet = false);

        void UnregisterAsAChildOf(IPeripheral peripheralParent, IPeripheral peripheralChild);

        void UnregisterAsAChildOf(IPeripheral peripheralParent, IRegistrationPoint registrationPoint);

        void UnregisterFromParent(IPeripheral peripheral);

        void ExchangeRegistrationPointForPeripheral(IPeripheral parent, IPeripheral child, IRegistrationPoint oldPoint, IRegistrationPoint newPoint);

        void Abort();

        IPeripheral this[string name] { get; }

        IntPtr AtomicMemoryStatePointer { get; }

        IntPtr StoreTablePointer { get; }

        int StoreTableBits { get; }

        IClockSource ClockSource { get; }

        IReadOnlyDictionary<int, GdbStub> GdbStubs { get; }

        bool HasRecorder { get; }

        bool HasPlayer { get; }

        Profiler Profiler { get; }

        string UserState { get; set; }

        [Obsolete(SystemBusObsoleteMessage)]
        IBusController SystemBus { get; }

        IPeripheralsGroupsManager PeripheralsGroups { get; }

        Platform Platform { get; set; }

        bool IsPaused { get; }

        bool IsAborted { get; }

        TimeStamp ElapsedVirtualTime { get; }

        TimeSourceBase LocalTimeSource { get; set; }

        DateTime RealTimeClockDateTime { get; }

        RealTimeClockMode RealTimeClockMode { get; set; }

        DateTime RealTimeClockStart { get; }

        bool InternalPause { get; }

        bool IgnorePeripheralRegistrationConditions { get; set; }

        event Action<IMachine> MachineReset;

        event Action<IMachine, IPeripheral> PeripheralReset;

        event Action<IMachine, PeripheralsChangedEventArgs> PeripheralsChanged;

        event Action<IMachine> RealTimeClockModeChanged;

        event Action<IMachine, MachineStateChangedEventArgs> StateChanged;

        const string SystemBusObsoleteMessage =
            // `nameof` isn't used for `SystemBus` because it triggers this very message that the property is obsolete.
            $"Machine's `SystemBus` property is going to be removed; use `{nameof(GetSystemBus)}(IPeripheral peripheral)` " +
            $"in code related to a specific peripheral and `{nameof(GetBusControllerByName)}(string name)` otherwise";
    }
}
