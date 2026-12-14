// Paces every request to Marktplaats, like a person clicking around instead of a robot hammering the site.
// Taken from the original project: at least 2.5 seconds between requests with a random spread, slower at night,
// and when Marktplaats blocks us (429/403): pause 3 minutes, double the wait, and only speed up again slowly.
// Matters extra on a cloud server, because Marktplaats blocks data-center addresses more easily.
public class RequestLimiter
{
    private const int MinDelayMs = 2500;
    private const int MaxDelayMs = 60000;

    private readonly Random random = new Random();
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
    private DateTime lastRequest = DateTime.MinValue;
    private DateTime calmUntil = DateTime.MinValue;

    public int DelayMs { get; private set; } = MinDelayMs;
    public DateTime PausedUntil { get; private set; } = DateTime.MinValue;
    public bool Night { get; set; }   // set by the watcher: requests are twice as slow at night
    public bool StopWhenBlocked { get; set; } // website mode: one block ends the whole run, nothing more is asked until the next one
    public bool WasBlocked { get; private set; }

    // Waits until it's this request's turn. One request at a time, never faster than the delay.
    public async Task WaitTurn()
    {
        await gate.WaitAsync();
        try
        {
            if (StopWhenBlocked && WasBlocked) { throw new HttpRequestException("stopped: Marktplaats is blocking this run"); }

            TimeSpan pause = PausedUntil - DateTime.Now;
            if (pause > TimeSpan.Zero)
            {
                await Task.Delay(pause);
            }

            double spread = 0.7 + random.NextDouble() * 0.6; // 70% to 130%, so the rhythm isn't robotic
            double delay = DelayMs * (Night ? 2 : 1) * spread;
            TimeSpan wait = lastRequest.AddMilliseconds(delay) - DateTime.Now;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            lastRequest = DateTime.Now;
        }
        finally
        {
            gate.Release();
        }
    }

    // A request worked: slowly go back to normal speed (not during the 15 calm minutes after a block).
    public void Success()
    {
        if (DateTime.Now < calmUntil)
        {
            return;
        }

        DelayMs = Math.Max(MinDelayMs, (int)(DelayMs * 0.97));
    }

    // Marktplaats said "too many requests" or "forbidden".
    public void Blocked()
    {
        WasBlocked = true;
        DelayMs = Math.Min(MaxDelayMs, DelayMs * 2);
        PausedUntil = DateTime.Now.AddMinutes(3);
        calmUntil = DateTime.Now.AddMinutes(15);
        Console.WriteLine($"Blocked by Marktplaats: pausing 3 minutes, then {DelayMs} ms between requests");
    }

    public static bool IsBlock(Exception ex)
    {
        return ex is HttpRequestException http &&
               (http.StatusCode == System.Net.HttpStatusCode.TooManyRequests || http.StatusCode == System.Net.HttpStatusCode.Forbidden);
    }
}
