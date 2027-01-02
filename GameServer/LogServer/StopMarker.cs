namespace Game.LogServer;

// Cooperative per-config stop marker. No process-name/PID killing.
internal static class StopMarker
{
    public static async Task WatchAsync(string? path,CancellationTokenSource stop)
    {
        if(string.IsNullOrWhiteSpace(path))return;
        if(!Path.IsPathFullyQualified(path))throw new InvalidDataException("Stop marker must be absolute.");
        try
        {
            while(!stop.IsCancellationRequested)
            {
                if(File.Exists(path)){stop.Cancel();return;}
                await Task.Delay(500,stop.Token);
            }
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
    }
}
