using Sankrav.Identity.Client;

namespace MessageBridge.Admin;

// Remember only the generation. A restart requires another successful operator sign-in.
// Test sign-ins have their own durable, expiring grant and never reach this path.
internal sealed class PublisherSignIns
{
    private long _pending;
    private long _reported;

    internal void Record(long generation)
    {
        if (generation > Interlocked.Read(ref _reported))
        {
            Interlocked.Exchange(ref _pending, generation);
        }
    }

    internal async Task FlushAsync(AssignedIdentity assigned, CancellationToken ct)
    {
        var generation = Interlocked.Read(ref _pending);
        if (generation == 0)
        {
            return;
        }
        if (generation == assigned.Generation)
        {
            try
            {
                await assigned.ReportAsync(generation, ct);
                Interlocked.Exchange(ref _reported, generation);
            }
            catch (IdentityClientException ex) when (ex.Code != "stale_evidence")
            {
                return;
            }
            catch (IdentityClientException)
            {
                // A superseded sign-in cannot acknowledge the new assignment.
            }
        }
        Interlocked.CompareExchange(ref _pending, 0, generation);
    }
}
