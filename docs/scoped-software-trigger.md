# Scoped software trigger

The optional `SoftwareTrigger` scoped control capability applies to one accepted single-cycle capture. Subscribe to `captureReady` before starting, then use the event's `requestId`, `jobId`, and `captureId` together with its app, instance, and workspace activation identity.

The C# client checks the event catalog for the capability and the same target before sending:

```csharp
var response = await client.SoftwareTriggerScopedAsync(target, new SoftwareTriggerRequest
{
    RequestId = ready.RequestId!,
    JobId = ready.JobId!,
    CaptureId = ready.CaptureId!,
}, cancellationToken);
```

An absent capability means the client throws `NotSupportedException` without sending a control request. A rejected response means the capture was unavailable or the operation did not complete successfully. A failed or uncertain result must not be retried by issuing a new capture or changing its identity. Identical retries for an active capture observe the same result.

Subscribe to `captureCompleted`, `resultCreated`, and `runCompleted` to correlate subsequent events by the same work identifiers. A successful trigger response does not itself establish that a result was created.
