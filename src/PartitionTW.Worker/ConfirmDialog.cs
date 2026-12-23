using System.Diagnostics;
using System.Runtime.InteropServices;
using PartitionTW.App;
using PartitionTW.Core;

namespace PartitionTW.Worker;

// Trusted Confirmation Gate (design §4.5): a native comctl32 v6 TaskDialogIndirect owned by this
// High-IL process. A Medium-IL program cannot click or type into it (UIPI). Rules:
// - every line is generated from what the worker read itself (TextLine facts);
// - "I have backed up" check box, unchecked by default; default button = Cancel;
// - Confirm stays disabled until the box is checked AND the dialog has been shown for 2 seconds AND it
//   has been the foreground window for the last second (re-armed whenever it loses focus);
// - a Confirm click that arrives before those conditions hold is refused by the callback;
// - the dialog cancels itself after 15 minutes without an answer.
internal sealed class ConfirmDialog
{
    private const int ConfirmId = 100, IdCancel = 2;
    private const long EnableDelayMs = 2000, ForegroundMs = 1000, AutoCancelMs = 15 * 60 * 1000;
    private const uint TdfAllowDialogCancellation = 0x0008, TdfCallbackTimer = 0x0800, TdfSizeToContent = 0x01000000;
    private const uint TdcbfCancelButton = 0x0008;
    private const int TdnCreated = 0, TdnButtonClicked = 2, TdnTimer = 4, TdnVerificationClicked = 8;
    private const uint TdmClickButton = 0x0400 + 102, TdmEnableButton = 0x0400 + 111;
    private const int SOk = 0, SFalse = 1;
    private static readonly IntPtr WarningIcon = new(0xFFFF), ErrorIcon = new(0xFFFE);

    private readonly Stopwatch clock = new();
    private readonly Action<string> log;
    private bool verified, enabled, autoCancelled;
    private long? foregroundSince;
    private TaskDialogCallback? keepAlive;

    private ConfirmDialog(Action<string> log) => this.log = log;

    public static bool Show(ConfirmationText text, Action<string> log) => new ConfirmDialog(log).Run(text);

    private bool Run(ConfirmationText text)
    {
        var strings = new List<IntPtr>();
        IntPtr S(string value) { var p = Marshal.StringToHGlobalUni(value); strings.Add(p); return p; }
        var buttons = Marshal.AllocHGlobal(Marshal.SizeOf<TaskDialogButton>());
        try
        {
            Marshal.StructureToPtr(new TaskDialogButton { ButtonId = ConfirmId, ButtonText = S(L.T("確認執行")) }, buttons, false);
            keepAlive = Callback;
            var content = string.Join("\n", text.Facts.Select(x => x.Format(L.T)));
            var details = string.Join("\n", text.Details.Select((x, i) => $"{i + 1}. {x.Format(L.T)}"));
            var config = new TaskDialogConfig
            {
                Size = (uint)Marshal.SizeOf<TaskDialogConfig>(),
                Flags = TdfAllowDialogCancellation | TdfCallbackTimer | TdfSizeToContent,
                CommonButtons = TdcbfCancelButton,
                WindowTitle = S(L.T(WorkerPlanner.Title)),
                MainIcon = text.Destructive ? ErrorIcon : WarningIcon,
                MainInstruction = S(text.Instruction.Format(L.T)),
                Content = S(content),
                ButtonCount = 1,
                Buttons = buttons,
                DefaultButton = IdCancel,
                VerificationText = S(L.T("我已備份重要資料")),
                ExpandedInformation = details.Length == 0 ? IntPtr.Zero : S(details),
                ExpandedControlText = details.Length == 0 ? IntPtr.Zero : S(L.T("隱藏詳細步驟")),
                CollapsedControlText = details.Length == 0 ? IntPtr.Zero : S(L.T("顯示詳細步驟")),
                Footer = S(L.T("確認鈕會在勾選上方方塊並等待 2 秒後啟用。")),
                FooterIcon = IntPtr.Zero,
                Callback = Marshal.GetFunctionPointerForDelegate(keepAlive),
            };
            clock.Restart();
            var hr = TaskDialogIndirect(ref config, out var button, out _, out var checkedFlag);
            clock.Stop();
            var confirmed = hr == 0 && button == ConfirmId && checkedFlag != 0 && verified && !autoCancelled;
            log($"CONFIRM result={(confirmed ? "confirmed" : "cancelled")} hr=0x{hr:X8} button={button} verified={checkedFlag != 0} elapsed_ms={clock.ElapsedMilliseconds}");
            return confirmed;
        }
        finally
        {
            Marshal.DestroyStructure<TaskDialogButton>(buttons);
            Marshal.FreeHGlobal(buttons);
            foreach (var p in strings) Marshal.FreeHGlobal(p);
        }
    }

    private int Callback(IntPtr hwnd, int notification, IntPtr wParam, IntPtr lParam, IntPtr refData)
    {
        var ms = clock.ElapsedMilliseconds;
        switch (notification)
        {
            case TdnCreated:
                SendMessageW(hwnd, TdmEnableButton, ConfirmId, IntPtr.Zero);
                SetForegroundWindow(hwnd);
                break;
            case TdnVerificationClicked:
                verified = wParam != IntPtr.Zero;
                Refresh(hwnd, ms);
                break;
            case TdnTimer:
                Refresh(hwnd, ms);
                if (ms >= AutoCancelMs && !autoCancelled)
                {
                    autoCancelled = true;
                    PostMessageW(hwnd, TdmClickButton, IdCancel, IntPtr.Zero);
                }
                break;
            case TdnButtonClicked:
                if (wParam.ToInt32() == ConfirmId && !Allowed(hwnd, ms))
                {
                    log($"CONFIRM early click refused elapsed_ms={ms}");
                    return SFalse;
                }
                break;
        }
        return SOk;
    }

    private bool Allowed(IntPtr hwnd, long ms)
    {
        if (GetForegroundWindow() != hwnd) foregroundSince = null;
        else foregroundSince ??= ms;
        return verified && ms >= EnableDelayMs && foregroundSince is { } since && ms - since >= ForegroundMs;
    }

    private void Refresh(IntPtr hwnd, long ms)
    {
        var allow = Allowed(hwnd, ms);
        if (allow == enabled) return;
        enabled = allow;
        SendMessageW(hwnd, TdmEnableButton, ConfirmId, allow ? new IntPtr(1) : IntPtr.Zero);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int TaskDialogCallback(IntPtr hwnd, int notification, IntPtr wParam, IntPtr lParam, IntPtr refData);

    // commctrl.h wraps the TaskDialog structures in pshpack1.h, so Pack = 1 on every architecture.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TaskDialogButton
    {
        public int ButtonId;
        public IntPtr ButtonText;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TaskDialogConfig
    {
        public uint Size;
        public IntPtr Parent;
        public IntPtr Instance;
        public uint Flags;
        public uint CommonButtons;
        public IntPtr WindowTitle;
        public IntPtr MainIcon;
        public IntPtr MainInstruction;
        public IntPtr Content;
        public uint ButtonCount;
        public IntPtr Buttons;
        public int DefaultButton;
        public uint RadioButtonCount;
        public IntPtr RadioButtons;
        public int DefaultRadioButton;
        public IntPtr VerificationText;
        public IntPtr ExpandedInformation;
        public IntPtr ExpandedControlText;
        public IntPtr CollapsedControlText;
        public IntPtr FooterIcon;
        public IntPtr Footer;
        public IntPtr Callback;
        public IntPtr CallbackData;
        public uint Width;
    }

    [DllImport("comctl32.dll")]
    private static extern int TaskDialogIndirect(ref TaskDialogConfig config, out int button, out int radioButton, out int verificationFlagChecked);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, nint wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint message, nint wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
