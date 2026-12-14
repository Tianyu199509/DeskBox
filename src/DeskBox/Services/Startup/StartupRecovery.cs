namespace DeskBox.Services;

internal static class StartupRecovery
{
    // Only wait for a known offline data volume. Interactive launches retain
    // their retry/reset prompt. No mutex is held during this backoff.
    internal static bool WaitForDataVolume(Func<bool> unavailable, Action<int> delay, Action refresh)
    {
        for (int waitMs = 500; waitMs <= 8000 && unavailable(); waitMs *= 2)
        {
            delay(waitMs);
            refresh();
        }
        return !unavailable();
    }

    // Normal launches incur no delay. After an interrupted launch give Explorer
    // a bounded chance to create its shell before initializing WinUI again.
    internal static int WaitForShell(bool recovering, Func<bool> ready, Action<int> delay)
    {
        int elapsed = 0;
        while (recovering && elapsed < 3000 && !ready())
        {
            delay(100);
            elapsed += 100;
        }
        return elapsed;
    }

    internal static bool DeferNotificationCapture(bool primary, bool startup, bool notification) =>
        primary && startup && !notification;
}
