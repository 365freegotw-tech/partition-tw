using System.ComponentModel;

namespace PartitionTW.Core;

internal static class StateRetry
{
    private const int ErrorAccessDenied = 5, ErrorSharingViolation = 32, ErrorLockViolation = 33;
    private static ReadOnlySpan<int> Delays => [10, 20, 40, 80, 120, 200, 300, 500];

    internal static void Run(Func<bool, IOException?> attempt, Action<int> delay)
    {
        var delays = Delays;
        for (var retry = 0; ; retry++)
        {
            var error = attempt(retry != 0);
            if (error is null) return;
            if (retry == delays.Length || error.InnerException is not Win32Exception
                { NativeErrorCode: ErrorAccessDenied or ErrorSharingViolation or ErrorLockViolation })
                throw error;

            delay(delays[retry]);
        }
    }
}
