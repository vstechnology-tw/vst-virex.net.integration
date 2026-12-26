using Stateless;
using Virex.NET.Contracts;

namespace Virex.NET.Simulator.Core;

public sealed partial class SimulatorSession
{
    private static readonly TimeSpan StatePreviewDelay = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private readonly object _deinitializationGate = new object();
    private readonly List<ResultSummary> _results = new List<ResultSummary>();
    private readonly StateMachine<SimulatorState, SimulatorTrigger> _machine;
    private int _resultSequence;
    private ProductInfo? _activeRunProductInfo;
    private string _activeRunCondition = string.Empty;
    private string? _activeRunInspectionMode;
    private readonly string _resultRootDirectory;
    private CancellationTokenSource? _singleRunCompletion;
    private CancellationTokenSource? _continuousRun;
    private int _deinitializeFailuresRemaining;
    private string? _deinitializeFailureMessage;
    private string? _pendingPersistenceFault;
    private Task<CommandResponse>? _activeDeinitialization;
    private DateTimeOffset? _recoveryStartedAt;
    private string? _recoverySource;
    private string? _recoveryPhase;
    private string? _recoveryDetails;
    private string? _recoveryErrorCode;
    private string? _publishedError;

    public SimulatorSession(string? resultRootDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(resultRootDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "results")
            : resultRootDirectory!;
        _resultRootDirectory = Path.GetFullPath(root);

        State = SimulatorState.Uninitialized;
        ProductInfo = new ProductInfo
        {
            LotID = "LOT-001",
            WaferID = "W01",
            Recipe = "RCP-A",
            Slot = "1",
            FoupID = "FOUP-A",
            ChamberID = "CH-1",
        };

        _machine = new StateMachine<SimulatorState, SimulatorTrigger>(
            () => State,
            state => State = state);
        ConfigureStateMachine();
    }

    public event EventHandler<SystemStatus>? StatusChanged;
    public event EventHandler<ProductInfo>? ProductInfoChanged;
    public event EventHandler<ImageGrabbedInfo>? ImageGrabbed;
    public event EventHandler<ResultSummary>? ResultCreated;
    public event EventHandler<ErrorInfo>? ErrorChanged;
    public event EventHandler<CommandResponse>? CommandRejected;
    public event EventHandler<string>? Log;

    public SimulatorState State { get; private set; }

    public SystemStatus Status => new SystemStatus
    {
        State = SimulatorStateNames.ToDto(State),
        RecoveryAction = RecoveryActionFor(State),
        ErrorCode = RecoveryActionFor(State) is null ? null : _recoveryErrorCode,
        RecoveryStartedAt = RecoveryActionFor(State) is null ? null : _recoveryStartedAt,
        RecoverySource = RecoveryActionFor(State) is null ? null : _recoverySource,
        RecoveryPhase = RecoveryActionFor(State) is null ? null : _recoveryPhase,
        RecoveryDetails = RecoveryActionFor(State) is null ? null : _recoveryDetails,
    };

    public ErrorInfo Error { get; private set; } = new ErrorInfo
    {
        HasError = false,
        State = SystemStates.Uninitialized,
        RecoveryAction = null,
    };

    public ProductInfo ProductInfo { get; private set; }

    public ResultSummary[] Results
    {
        get
        {
            lock (_results)
            {
                return _results.ToArray();
            }
        }
    }

    public Task<CommandResponse> InitializeAsync(CancellationToken cancellationToken = default) =>
        new InitializeSystemCommandHandler(this).Handle(new InitializeSystemCommand(), cancellationToken).AsTask();

    public Task<CommandResponse> DeinitializeAsync(CancellationToken cancellationToken = default) =>
        DeinitializeFromSourceAsync(OperationSource.External, cancellationToken);

    public void ConfigureDeinitializeFailures(int attempts, string? message = null)
    {
        if (attempts < 0)
            throw new ArgumentOutOfRangeException(nameof(attempts));

        Volatile.Write(ref _deinitializeFailuresRemaining, attempts);
        _deinitializeFailureMessage = message;
    }

    /// <summary>Actual synthetic acquisition-fault producer. A nonempty message is required;
    /// invalid input throws ArgumentException. Latches Faulted, returning a rejected requires_reset response,
    /// and never automatically resets or initializes. Cancellation before gate admission has no effects.
    /// State and event identity serialize on the session gate; this session owns cancellation and run resources.</summary>
    public async Task<CommandResponse> SimulateAcquisitionFaultAsync(
        string message,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("A fault message is required.", nameof(message));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_shutdownRequested || State is not SimulatorState.Running and not SimulatorState.Ready and not SimulatorState.Faulted)
                return Reject("SimulateAcquisitionFault");
            var work = SnapshotActiveWork();
            var source = _alarmSources[AcquisitionAlarmName];
            await LatchAlarmFaultUnderGateAsync(source, message, work).ConfigureAwait(false);
            if (!_shutdownRequested) PublishAlarm(source, message, work);
            return Reject("SimulateAcquisitionFault", CommandErrorCodes.RequiresReset, "The simulated acquisition fault requires reset.");
        }
        finally
        {
            _gate.Release();
        }
    }
    public Task<CommandResponse> SetProductInfoAsync(ProductInfo productInfo, CancellationToken cancellationToken = default) =>
        new SetProductInfoCommandHandler(this).Handle(new SetProductInfoCommand(productInfo), cancellationToken).AsTask();

    public Task<CommandResponse> StartAsync(SystemStartRequest request, CancellationToken cancellationToken = default) =>
        new StartSystemCommandHandler(this).Handle(new StartSystemCommand(request), cancellationToken).AsTask();

    public Task<CommandResponse> StopAsync(SystemStopRequest? request = null, CancellationToken cancellationToken = default) =>
        new StopSystemCommandHandler(this).Handle(new StopSystemCommand(request ?? new SystemStopRequest()), cancellationToken).AsTask();

    public Task<CommandResponse> RunCompletedAsync(CancellationToken cancellationToken = default) =>
        HandleCompletionAsync("RunCompleted", SimulatorTrigger.RunCompleted, cancellationToken);

    /// <summary>Diagnostic ErrorInfo producer only. It does not represent a classified hardware/module Alarm.</summary>
    public void EmitError(string message)
    {
        var safeMessage = RecoveryMessageSanitizer.Sanitize(message) ?? "Simulated error.";
        if (State == SimulatorState.Deinitializing)
            BeginRecovery(safeMessage, "Simulator", "Error", "simulated_error");
        else
            ClearRecovery();
        var error = new ErrorInfo
        {
            HasError = true,
            Message = safeMessage,
            State = SimulatorStateNames.ToDto(State),
            RecoveryAction = RecoveryActionFor(State),
            ErrorCode = "simulated_error",
            RecoveryStartedAt = RecoveryActionFor(State) is null ? null : _recoveryStartedAt,
            RecoverySource = RecoveryActionFor(State) is null ? null : _recoverySource,
            RecoveryPhase = RecoveryActionFor(State) is null ? null : _recoveryPhase,
            RecoveryDetails = RecoveryActionFor(State) is null ? null : _recoveryDetails,
        };
        LogMessage("Error emitted: " + safeMessage);
        PublishError(error);
    }

    public ResultSummary[] QueryResults(string? lotID, string? waferID, string? recipe) =>
        Results
            .Where(x => Match(x.LotID, lotID) && Match(x.WaferID, waferID) && Match(x.Recipe, recipe))
            .Take(100)
            .ToArray();

    public void WriteLog(string message) => LogMessage(message);

    internal async Task<CommandResponse> HandleInitializeAsync(CancellationToken cancellationToken, OperationSource source = OperationSource.External, ControlTarget? expectedTarget = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CheckControlTarget("Initialize", expectedTarget) is { } targetDenied) return targetDenied;
            if (CheckOperationSource("Initialize", source) is { } denied) return denied;
            if (!CanFire(SimulatorTrigger.Initialize))
                return Reject("Initialize");

            await FireAsync(SimulatorTrigger.Initialize).ConfigureAwait(false);
            await DelayForStatePreviewAsync(cancellationToken).ConfigureAwait(false);
            LoadRecipe(ProductInfo.RecipeOr);
            await FireAsync(SimulatorTrigger.InitializationCompleted).ConfigureAwait(false);
            return Accept("Initialize", "Initialized.");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<CommandResponse> HandleDeinitializeAsync(CancellationToken cancellationToken, OperationSource source = OperationSource.External, ControlTarget? expectedTarget = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CheckControlTarget("Deinitialize", expectedTarget) is { } targetDenied) return targetDenied;
            if (CheckOperationSource("Deinitialize", source) is { } denied) return denied;
            return await HandleDeinitializeUnderGateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CommandResponse> HandleDeinitializeUnderGateAsync(
        CancellationToken cancellationToken, string command = "Deinitialize", bool transitionAlreadyStarted = false)
    {
        if (!CanFire(SimulatorTrigger.Deinitialize))
            return Reject(command);

        var failureMessage = RecoveryMessageSanitizer.Sanitize(
            _deinitializeFailureMessage
            ?? "Simulated deinitialization failed.")
            ?? "Simulated deinitialization failed.";
        var hasPendingFailure = HasPendingDeinitializeFailure();
        if (hasPendingFailure && !Error.HasError)
        {
            BeginRecovery(
                failureMessage,
                "cleanup",
                "Deinitializing",
                CommandErrorCodes.RequiresDeinitialize);
        }

        if (!transitionAlreadyStarted) await FireAsync(SimulatorTrigger.Deinitialize).ConfigureAwait(false);
        if (hasPendingFailure && !Error.HasError)
            SetError(failureMessage);
        await DelayForStatePreviewAsync(cancellationToken).ConfigureAwait(false);

        if (TryConsumeDeinitializeFailure())
        {
            if (!Error.HasError) SetError(failureMessage);
            await FireAsync(SimulatorTrigger.Fault).ConfigureAwait(false);
            SetError(Error.Message);
            if (command != "Reset" && !_shutdownRequested)
                PublishAlarm(_alarmSources[CleanupAlarmName], failureMessage, null);
            return Reject(
                command,
                CommandErrorCodes.CleanupFailed,
                failureMessage);
        }

        ClearRecovery();
        ClearLoadedRecipe();
        await FireAsync(SimulatorTrigger.DeinitializationCompleted).ConfigureAwait(false);
        SetError(null);
        return Accept(command, "Deinitialized.");
    }
    internal async Task<CommandResponse> HandleSetProductInfoAsync(ProductInfo productInfo, CancellationToken cancellationToken, OperationSource source = OperationSource.External, ControlTarget? expectedTarget = null)
    {
        if (expectedTarget is null && CheckOperationSource("SetProductInfo", source) is { } sourceDenied) return sourceDenied;
        if (expectedTarget is null && State != SimulatorState.Ready) return Reject("SetProductInfo");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CheckControlTarget("SetProductInfo", expectedTarget) is { } targetDenied) return targetDenied;
            if (CheckOperationSource("SetProductInfo", source) is { } denied) return denied;
            if (!CanFire(SimulatorTrigger.SetProductInfo))
                return Reject("SetProductInfo");

            await FireAsync(SimulatorTrigger.SetProductInfo).ConfigureAwait(false);
            try
            {
                await DelayForStatePreviewAsync(cancellationToken).ConfigureAwait(false);
                ProductInfo = productInfo.Snapshot();
                LoadRecipe(ProductInfo.RecipeOr);
                await FireAsync(SimulatorTrigger.ProductInfoUpdateCompleted).ConfigureAwait(false);
                LogEvent("productInfoChanged", ProductInfo);
                ProductInfoChanged?.Invoke(this, ProductInfo);
                LogMessage("ProductInfo updated: " + FormatProductInfoForLog(ProductInfo));
            }
            catch
            {
                if (State == SimulatorState.UpdatingProductInfo)
                    await FireAsync(SimulatorTrigger.ProductInfoUpdateCompleted).ConfigureAwait(false);
                throw;
            }
            return Accept("SetProductInfo", "ProductInfo updated.");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<CommandResponse> HandleStartAsync(SystemStartRequest request, CancellationToken cancellationToken, OperationSource source = OperationSource.External, ControlTarget? expectedTarget = null, bool requireRemote = false)
    {
        if (expectedTarget is null && CheckOperationSource("Start", source, request.RequestId) is { } sourceDenied) return sourceDenied;
        if (expectedTarget is null && State != SimulatorState.Ready) return Reject("Start", requestId: request.RequestId);
        var suppliedProduct = request.ProductInfo?.Snapshot();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CheckControlTarget("Start", expectedTarget, request.RequestId) is { } targetDenied) return targetDenied;
            if (CheckOperationSource("Start", source, request.RequestId) is { } denied) return denied;
            if (requireRemote && _operationMode != OperationModes.Remote)
                return Reject("Start", CommandErrorCodes.OperationNotAllowed, "Remote operation mode is required.", request.RequestId);
            if (!CanFire(SimulatorTrigger.Start))
                return Reject("Start", requestId: request.RequestId);

            if (!ControlRunModes.TryNormalize(request.RunMode, out var runMode))
                return Reject("Start", CommandErrorCodes.InvalidRunMode, "Invalid run mode.", request.RequestId);

            if (!InspectionModes.IsValid(request.InspectionMode))
                return Reject("Start", CommandErrorCodes.InvalidInspectionMode, "Invalid inspection mode.", request.RequestId);

            var condition = NormalizeCondition(request.Condition);
            if (condition.Length > 0)
                LogMessage("Start condition: " + condition);
            LogMessage("Start run mode: " + runMode);

            var acceptedProduct = (suppliedProduct ?? ProductInfo).Snapshot();
            _activeRunProductInfo = acceptedProduct;
            _activeRunCondition = condition;
            _activeRunInspectionMode = request.InspectionMode;
            _pendingPersistenceFault = null;
            _activeWorkspaceScope = CurrentWorkspaceScope;
            _activeOperationContext = _operationContextForTests;
            _activeRequestId = request.RequestId;
            _activeJobId = Guid.NewGuid().ToString("N");
            if (!PrepareCapture())
            {
                InvalidateCapture();
                return Reject("Start", CommandErrorCodes.CapturePreparationFailed, "Simulated source preparation failed.", request.RequestId);
            }
            // Admission under _gate: rejected requests leave the preceding current result intact.
            ProductInfo = acceptedProduct.Snapshot();
            if (suppliedProduct is not null) LoadRecipe(ProductInfo.RecipeOr);
            _currentResultId = null;
            if (suppliedProduct is not null)
            {
                LogEvent("productInfoChanged", acceptedProduct, isolateObservers: true);
                NotifyStartObservers(ProductInfoChanged, () => acceptedProduct.Snapshot());
            }
            await FireAsync(SimulatorTrigger.Start).ConfigureAwait(false);
            AnnounceCaptureReady();
            if (runMode == ControlRunModes.SingleRun)
            {
                _singleRunCompletion = new CancellationTokenSource();
                TrackRunTask(CompleteRunAfterDelayAsync(_singleRunCompletion.Token));
            }
            else
            {
                _continuousRun = new CancellationTokenSource();
                TrackRunTask(EmitContinuousResultsAsync(_continuousRun.Token));
            }

            var response = Accept("Start", "Started.");
            response.JobId = _activeJobId;
            response.CaptureId = _captureCycle!.CaptureId;
            response.RequestId = _activeRequestId;
            response.AppId = AppId;
            response.InstanceId = InstanceId;
            response.OperationContext = _activeOperationContext;
            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<CommandResponse> HandleStopAsync(SystemStopRequest request, CancellationToken cancellationToken, OperationSource source = OperationSource.External, ControlTarget? expectedTarget = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CheckControlTarget("Stop", expectedTarget) is { } targetDenied) return targetDenied;
            if (CheckOperationSource("Stop", source) is { } denied) return denied;
            return await StopUnderGateAsync(request).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CommandResponse> StopUnderGateAsync(SystemStopRequest request)
    {
        if (!CanFire(SimulatorTrigger.Stop)) return Reject("Stop");
        StopActiveRunTimers();
        await EndRunTransitionAsync(SimulatorTrigger.Stop).ConfigureAwait(false);
        LogMessage(string.IsNullOrWhiteSpace(request.Reason) ? "Stopped." : "Stopped. reason=" + request.Reason);
        return Accept("Stop", "Stopped.");
    }

    private async Task HandleCaptureFailureUnderGateAsync()
    {
        var message = _pendingPersistenceFault;
        _pendingPersistenceFault = null;
        if (message is null)
        {
            await StopUnderGateAsync(new SystemStopRequest { Reason = "Simulator artifact persistence failed." }).ConfigureAwait(false);
            return;
        }
        var work = SnapshotActiveWork();
        var source = _alarmSources[PersistenceAlarmName];
        await LatchAlarmFaultUnderGateAsync(source, message, work).ConfigureAwait(false);
        if (!_shutdownRequested) PublishAlarm(source, message, work);
    }

    private async Task<CommandResponse> HandleCompletionAsync(string command, SimulatorTrigger trigger, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_shutdownRequested)
                return Reject(command, CommandErrorCodes.InvalidState, "Simulator host is shutting down.");

            if (!CanFire(trigger))
                return Reject(command);

            if (trigger == SimulatorTrigger.RunCompleted)
            {
                StopActiveRunTimers();
                if (!EmitCapture())
                {
                    await HandleCaptureFailureUnderGateAsync().ConfigureAwait(false);
                    return Accept(command, "Run completed with errors.");
                }
            }

            await EndRunTransitionAsync(trigger).ConfigureAwait(false);
            return Accept(command, command + ".");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ConfigureStateMachine()
    {
        _machine.Configure(SimulatorState.Uninitialized)
            .Permit(SimulatorTrigger.Fault, SimulatorState.Faulted)
            .Permit(SimulatorTrigger.Initialize, SimulatorState.Initializing);

        _machine.Configure(SimulatorState.Initializing)
            .Permit(SimulatorTrigger.InitializationCompleted, SimulatorState.Ready);

        _machine.Configure(SimulatorState.Ready)
            .Permit(SimulatorTrigger.Fault, SimulatorState.Faulted)
            .Permit(SimulatorTrigger.SetProductInfo, SimulatorState.UpdatingProductInfo)
            .Permit(SimulatorTrigger.Start, SimulatorState.Running)
            .Permit(SimulatorTrigger.Deinitialize, SimulatorState.Deinitializing);

        _machine.Configure(SimulatorState.UpdatingProductInfo)
            .Permit(SimulatorTrigger.ProductInfoUpdateCompleted, SimulatorState.Ready);

        _machine.Configure(SimulatorState.Running)
            .Permit(SimulatorTrigger.Stop, SimulatorState.Ready)
            .Permit(SimulatorTrigger.RunCompleted, SimulatorState.Ready);

        _machine.Configure(SimulatorState.Deinitializing)
            .Permit(SimulatorTrigger.Fault, SimulatorState.Faulted)
            .PermitReentry(SimulatorTrigger.Deinitialize)
            .Permit(SimulatorTrigger.DeinitializationCompleted, SimulatorState.Uninitialized);

        _machine.Configure(SimulatorState.Faulted)
            .Permit(SimulatorTrigger.Deinitialize, SimulatorState.Deinitializing);

        _machine.OnTransitionCompleted(t =>
        {
            var status = Status;
            LogMessage("Status: state=" + SimulatorStateNames.ToDto(t.Destination));
            LogEvent("statusChanged", status);
            if (t.Destination == SimulatorState.Running)
                LogEvent("runStarted", status);
            if (t.Source == SimulatorState.Running && t.Destination == SimulatorState.Ready)
                LogEvent("runCompleted", status);
            Error.State = SimulatorStateNames.ToDto(t.Destination);
            Error.RecoveryAction = RecoveryActionFor(t.Destination);
            Error.ErrorCode = Error.HasError ? _recoveryErrorCode : null;
            Error.RecoveryStartedAt = RecoveryActionFor(t.Destination) is null ? null : _recoveryStartedAt;
            Error.RecoverySource = RecoveryActionFor(t.Destination) is null ? null : _recoverySource;
            Error.RecoveryPhase = RecoveryActionFor(t.Destination) is null ? null : _recoveryPhase;
            Error.RecoveryDetails = RecoveryActionFor(t.Destination) is null ? null : _recoveryDetails;
            StatusChanged?.Invoke(this, status);
        });
    }

    private bool CanFire(SimulatorTrigger trigger) => _machine.CanFire(trigger);

    private Task FireAsync(SimulatorTrigger trigger) => _machine.FireAsync(trigger);

    private static Task DelayForStatePreviewAsync(CancellationToken cancellationToken) =>
        Task.Delay(StatePreviewDelay, cancellationToken);

    private CommandResponse Accept(string command, string message) =>
        new CommandResponse
        {
            Accepted = true,
            AppId = AppId, InstanceId = InstanceId, WorkspaceScope = CurrentWorkspaceScope,
            Command = command,
            State = SimulatorStateNames.ToDto(State),
            RecoveryAction = RecoveryActionFor(State),
            RecoveryStartedAt = RecoveryActionFor(State) is null ? null : _recoveryStartedAt,
            RecoverySource = RecoveryActionFor(State) is null ? null : _recoverySource,
            RecoveryPhase = RecoveryActionFor(State) is null ? null : _recoveryPhase,
            RecoveryDetails = RecoveryActionFor(State) is null ? null : _recoveryDetails,
            Message = message,
        };

    public CommandResponse ReportFailure(string command, string errorCode, string message, string? requestId = null) =>
        Reject(command, errorCode, message, requestId);

    private CommandResponse Reject(string command, string errorCode = CommandErrorCodes.InvalidState, string? message = null, string? requestId = null)
    {
        var response = new CommandResponse
        {
            Accepted = false,
            AppId = AppId, InstanceId = InstanceId, WorkspaceScope = CurrentWorkspaceScope,
            Command = command,
            RequestId = requestId,
            State = SimulatorStateNames.ToDto(State),
            RecoveryAction = RecoveryActionFor(State),
            ErrorCode = errorCode,
            RecoveryStartedAt = RecoveryActionFor(State) is null ? null : _recoveryStartedAt,
            RecoverySource = RecoveryActionFor(State) is null ? null : _recoverySource,
            RecoveryPhase = RecoveryActionFor(State) is null ? null : _recoveryPhase,
            RecoveryDetails = RecoveryActionFor(State) is null ? null : _recoveryDetails,
            Message = message ?? "Command is not valid in the current state.",
        };
        LogEvent("commandRejected", response);
        CommandRejected?.Invoke(this, response);
        return response;
    }

    private static string? RecoveryActionFor(SimulatorState state) =>
        state == SimulatorState.Faulted ? RecoveryActions.Reset
            : state == SimulatorState.Deinitializing ? RecoveryActions.Deinitialize : null;

    private void SetError(string? message)
    {
        var hasError = !string.IsNullOrWhiteSpace(message);
        PublishError(new ErrorInfo
        {
            HasError = hasError,
            Message = hasError ? message : null,
            State = SimulatorStateNames.ToDto(State),
            RecoveryAction = RecoveryActionFor(State),
            ErrorCode = hasError ? _recoveryErrorCode : null,
            RecoveryStartedAt = RecoveryActionFor(State) is null ? null : _recoveryStartedAt,
            RecoverySource = RecoveryActionFor(State) is null ? null : _recoverySource,
            RecoveryPhase = RecoveryActionFor(State) is null ? null : _recoveryPhase,
            RecoveryDetails = RecoveryActionFor(State) is null ? null : _recoveryDetails,
        });
    }

    private void PublishError(ErrorInfo next)
    {
        lock (_eventGate)
        {
            // One actual public value change feeds both generic and typed transports.
            // Transitions update Error in place, so an active error is also compared with what was last published.
            var value = ProtocolJson.Serialize(next);
            var changed = ProtocolJson.Serialize(Error) != value || (next.HasError && _publishedError != value);
            Error = next;
            if (!changed) return;
            _publishedError = value;
            LogEvent("errorChanged", next);
            ErrorChanged?.Invoke(this, next);
        }
    }

    private void BeginRecovery(
        string? details,
        string source,
        string phase,
        string errorCode)
    {
        _recoveryStartedAt ??= DateTimeOffset.UtcNow;
        _recoverySource = source;
        _recoveryPhase = phase;
        _recoveryDetails = RecoveryMessageSanitizer.Sanitize(details);
        _recoveryErrorCode = errorCode;
    }

    private void ClearRecovery()
    {
        _recoveryStartedAt = null;
        _recoverySource = null;
        _recoveryPhase = null;
        _recoveryDetails = null;
        _recoveryErrorCode = null;
    }


    private bool HasPendingDeinitializeFailure() =>
        Volatile.Read(ref _deinitializeFailuresRemaining) > 0;

    private bool TryConsumeDeinitializeFailure()
    {
        while (true)
        {
            var remaining = Volatile.Read(ref _deinitializeFailuresRemaining);
            if (remaining <= 0)
                return false;

            if (Interlocked.CompareExchange(
                    ref _deinitializeFailuresRemaining,
                    remaining - 1,
                    remaining) == remaining)
            {
                return true;
            }
        }
    }

    private bool EmitCapture()
    {
        var info = _activeRunProductInfo?.Snapshot() ?? ProductInfo.Snapshot();
        var condition = _activeRunCondition;
        var inspectionMode = _activeRunInspectionMode;
        var now = DateTime.Now;
        var lotID = SanitizePathSegment(info.LotIDOr, "LOT-UNKNOWN");
        if (_captureCycle is null)
        {
            if (!PrepareCapture()) return false;
            AnnounceCaptureReady();
        }
        var cycle = _captureCycle!;
        var captureId = cycle.CaptureId;
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");
        var imageGrabbed = new ImageGrabbedInfo
        {
            CaptureId = captureId,
            JobId = cycle.JobId,
            Timestamp = timestamp,
            LotID = info.LotIDOr,
            WaferID = info.WaferIDOr,
            Recipe = info.RecipeOr,
            Slot = info.SlotOr,
            FoupID = info.FoupIDOr,
            ChamberID = info.ChamberIDOr,
        };
        foreach (var source in _captureSources)
        {
            for (var frame = 1; frame <= _framesPerSource; frame++)
            {
                var image = ProtocolJson.Deserialize<ImageGrabbedInfo>(ProtocolJson.Serialize(imageGrabbed))!;
                image.SourceId = source;
                image.FrameId = source + "-" + frame;
                if (!cycle.AddImage(image)) return false;
                LogEvent("imageGrabbed", image);
                ImageGrabbed?.Invoke(this, image);
            }
            if (!cycle.CompleteSource(cycle.JobId, captureId, source, out var completed)) return false;
            if (completed is not null)
            {
                LogEvent("captureCompleted", completed);
                CaptureCompleted?.Invoke(this, completed);
            }
        }
        _captureCycle = null;

        var relativeRoot = Path.Combine(now.ToString("yyyyMMdd"), lotID);
        var artifactName = captureId;
        var imageRelative = ToPortablePath(Path.Combine(relativeRoot, artifactName + ".bmp"));
        var previewImageRelative = ToPortablePath(Path.Combine(relativeRoot, artifactName + ".jpg"));
        var resultRelative = ToPortablePath(Path.Combine(relativeRoot, artifactName + ".json"));
        var imagePath = Path.Combine(_resultRootDirectory, relativeRoot, artifactName + ".bmp");
        var previewImagePath = Path.Combine(_resultRootDirectory, relativeRoot, artifactName + ".jpg");
        var resultPath = Path.Combine(_resultRootDirectory, relativeRoot, artifactName + ".json");
        if (inspectionMode == InspectionModes.CaptureOnly)
        {
            try
            {
                WriteImages(imagePath, previewImagePath);
                File.WriteAllText(Path.Combine(_resultRootDirectory, relativeRoot, artifactName + ".capture.json"),
                    ProtocolJson.Serialize(new { capture = imageGrabbed, inspectionMode = InspectionModes.CaptureOnly }));
                LogMessage("Inspection skipped: " + captureId);
                return true;
            }
            catch (Exception ex)
            {
                _pendingPersistenceFault = "Failed to persist simulator capture " + captureId + ": " + ex.Message;
                return false;
            }
        }
        var result = new ResultSummary
        {
            ResultId = captureId,
            CaptureId = captureId,
            JobId = cycle.JobId,
            Timestamp = timestamp,
            LotID = info.LotIDOr,
            WaferID = info.WaferIDOr,
            Recipe = info.RecipeOr,
            Slot = info.SlotOr,
            FoupID = info.FoupIDOr,
            ChamberID = info.ChamberIDOr,
            AdditionalFields = info.AdditionalFields,
            Condition = condition,
            OverallResult = "OK",
            DefectCount = 0,
            ImageRelativePath = imageRelative,
            ResultRelativePath = resultRelative,
            ImagePath = imagePath,
            PreviewImagePath = previewImagePath,
            ResultPath = resultPath,
        };

        try
        {
            WriteArtifacts(result, imagePath, previewImagePath, resultPath);
        }
        catch (Exception ex)
        {
            _pendingPersistenceFault = "Failed to persist simulator artifacts for capture " + captureId + ": " + ex.Message;
            return false;
        }

        lock (_results)
        {
            _results.Insert(0, result);
            _resultRequestIds[result.ResultId] = _activeRequestId;
            _resultWorkspaceScopes[result.ResultId] = _activeWorkspaceScope?.Snapshot() ?? CurrentWorkspaceScope;
            _resultOperationContexts[result.ResultId] = _activeOperationContext;
            _uncommittedResultIds.Remove(result.ResultId);
            if (_activeJobId == result.JobId) _currentResultId = result.ResultId;
            if (_results.Count > 100)
            {
                _resultRequestIds.Remove(_results[_results.Count - 1].ResultId);
                _resultWorkspaceScopes.Remove(_results[_results.Count - 1].ResultId);
                _resultOperationContexts.Remove(_results[_results.Count - 1].ResultId);
                _results.RemoveAt(_results.Count - 1);
            }
        }
        LogEvent("resultCreated", result);

        LogMessage("Result emitted: " + captureId);
        ResultCreated?.Invoke(this, result);
        return true;
    }

    private static void WriteArtifacts(ResultSummary result, string imagePath, string previewImagePath, string resultPath)
    {
        WriteImages(imagePath, previewImagePath);
        // Preserve all legacy top-level summary fields, adding the new detail envelope.
        var artifact = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
            ProtocolJson.Serialize(result), ProtocolJson.Options)!;
        using var detailDocument = System.Text.Json.JsonDocument.Parse(ProtocolJson.Serialize(new ResultDetail
        {
            SchemaVersion = ResultDetail.CurrentSchemaVersion,
            ResultId = result.ResultId,
            Summary = result,
            Findings = [],
        }));
        artifact["detail"] = detailDocument.RootElement.Clone();
        File.WriteAllText(resultPath, ProtocolJson.Serialize(artifact));
    }

    private static void WriteImages(string imagePath, string previewImagePath)
    {
        var directory = Path.GetDirectoryName(imagePath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException("Simulator result directory could not be resolved.");

        Directory.CreateDirectory(directory);
        File.WriteAllBytes(imagePath, CreateDummyBmp());
        File.WriteAllBytes(previewImagePath, CreateDummyJpeg());
    }

    private static byte[] CreateDummyBmp() =>
        new byte[]
        {
            0x42, 0x4D, 0x3A, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x36, 0x00, 0x00, 0x00, 0x28, 0x00,
            0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00,
            0x00, 0x00, 0x01, 0x00, 0x18, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x13, 0x0B,
            0x00, 0x00, 0x13, 0x0B, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF,
            0xFF, 0x00,
        };

    private static byte[] CreateDummyJpeg() =>
        Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////2wBDAf//////////////////////////////////////////////////////////////////////////////////////wAARCAABAAEDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIQAxAAAAH/AP/EABQQAQAAAAAAAAAAAAAAAAAAABD/2gAIAQEAAQUCf//EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQMBAT8Bf//EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQIBAT8Bf//EABQQAQAAAAAAAAAAAAAAAAAAABD/2gAIAQEAAT8hH//Z");

    private static string ToPortablePath(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static string SanitizePathSegment(string value, string fallback)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
            candidate = candidate.Replace(invalid, '_');

        candidate = candidate.Replace('/', '_').Replace('\\', '_');
        return string.IsNullOrWhiteSpace(candidate) ? fallback : candidate;
    }

    private async Task CompleteRunAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StatePreviewDelay, cancellationToken).ConfigureAwait(false);
            await RunCompletedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task EmitContinuousResultsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(StatePreviewDelay, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || State != SimulatorState.Running)
                    return;

                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (cancellationToken.IsCancellationRequested || State != SimulatorState.Running) return;
                    if (!EmitCapture())
                    {
                        await HandleCaptureFailureUnderGateAsync().ConfigureAwait(false);
                        return;
                    }
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopActiveRunTimers()
    {
        var singleRunCompletion = _singleRunCompletion;
        if (singleRunCompletion is not null)
        {
            _singleRunCompletion = null;
            singleRunCompletion.Cancel();
            singleRunCompletion.Dispose();
        }

        var continuousRun = _continuousRun;
        if (continuousRun is not null)
        {
            _continuousRun = null;
            continuousRun.Cancel();
            continuousRun.Dispose();
        }
    }

    private void LogMessage(string message) => Log?.Invoke(this, message);

    // Called only while the existing session gate owns admission. Every observer is notified;
    // failures are retained for host shutdown instead of failing an already admitted Start.
    private void NotifyStartObservers<T>(EventHandler<T>? observers, Func<T> snapshot)
    {
        if (observers is null) return;
        foreach (EventHandler<T> observer in observers.GetInvocationList())
        {
            var value = snapshot();
            try { observer(this, value); }
            catch (Exception error)
            {
                _startObserverFailures.Add(error);
                System.Diagnostics.Trace.TraceWarning("Start observer failed: {0}", error.GetType().Name);
            }
        }
    }

    private void LogEvent<T>(string eventType, T payload, bool isolateObservers = false)
    {
        var json = ProtocolJson.Serialize(payload);
        var message = $"Event: {eventType} payload={json}";
        if (isolateObservers) NotifyStartObservers(Log, () => message);
        else LogMessage(message);
        if (payload is CommandResponse response)
        {
            // A rejected command has its own scope; it never borrows an active run.
            if (!_shutdownRequested)
                EmitEvent(eventType, json, response.RequestId, response.JobId, response.CaptureId,
                    sourceScope: CurrentWorkspaceScope, sourceOperationContext: response.OperationContext);
            return;
        }
        var work = _terminalEventScope ?? SnapshotActiveWork();
        var job = payload is ResultSummary result ? result.JobId : work?.JobId;
        var capture = payload is ResultSummary summary ? summary.CaptureId
            : payload is CaptureReadyInfo ready ? ready.CaptureId
            : payload is CaptureCompletedInfo completed ? completed.CaptureId
            : payload is ImageGrabbedInfo image ? image.CaptureId : work?.CaptureId;
        if (!_shutdownRequested)
            EmitEventCore(eventType, json, work?.RequestId, job, capture, (payload as ResultSummary)?.ResultId,
                false, work?.WorkspaceScope, work?.OperationContext, isolateObservers);
    }

    private static bool Match(string value, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(value, filter, StringComparison.OrdinalIgnoreCase);

    private static string FormatProductInfoForLog(ProductInfo info) =>
        $"lotID={info.LotIDOr}, waferID={info.WaferIDOr}, recipe={info.RecipeOr}, slot={info.SlotOr}, foupID={info.FoupIDOr}, chamberID={info.ChamberIDOr}";

    private static string NormalizeCondition(string? condition) =>
        string.IsNullOrWhiteSpace(condition) ? string.Empty : condition!.Trim();

}
