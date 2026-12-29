using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // The Web gateway holds just one active execution. Re-establish that exact pin
    // immediately before a read and serialize with the detail panel's own reads.
    bool detailPinDisplaced;

    sealed class DetailGuard(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    async Task<DetailGuard> DetailRead(EngineSession engine, Instance source, Instance? pin, CancellationToken token)
    {
        await logReads.WaitAsync(token);
        try
        {
            if (detailPinDisplaced && pin != null)
            {
                await PinExecution(engine, source, pin, token);
                detailPinDisplaced = false;
            }
            if (overview == null) detailPinDisplaced = false;
            return new(logReads);
        }
        catch { logReads.Release(); throw; }
    }

    async Task<IDisposable> LiveRead(EngineSession engine, Instance source, CancellationToken token)
    {
        var guard = await DetailRead(engine, source, null, token);
        detailPinDisplaced = overview != null;
        return guard;
    }
}
