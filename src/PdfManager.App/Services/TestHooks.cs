#if DEBUG
using System.Runtime.InteropServices;

namespace PdfManager.App.Services;

// 試験用(配布用の exe には入らない)
public static class TestHooks
{
    // Windows が部品を片付ける段階に入ると止まり続ける状態を作る。そこを通らずに終わること(決定ログ NA-1)を確かめるため
    public static void StickOnExitIfRequested()
    {
        if (Environment.GetEnvironmentVariable("PDFMANAGER_TEST_STICK_ON_EXIT") != "1")
        {
            return;
        }
        var sleep = NativeLibrary.GetExport(NativeLibrary.Load("kernel32.dll"), "Sleep");
        var ok = FlsSetValue(FlsAlloc(sleep), unchecked((IntPtr)0xFFFFFFFFL));
        LifecycleLog.Write($"試験用:片付けの段階で止まる状態を作りました({ok})");
    }

    [DllImport("kernel32.dll")]
    private static extern uint FlsAlloc(IntPtr callback);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlsSetValue(uint index, IntPtr value);
}
#endif
