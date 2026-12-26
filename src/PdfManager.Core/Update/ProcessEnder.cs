using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PdfManager.Core.Update;

public enum ProcessState
{
    // もうない
    Gone,
    // 終了の処理に入っている(すぐに消えるか、Windows の最後の片付けで止まっている)
    Exiting,
    // ふつうに動いている(調べられないものも、安全のためこちらにする)
    Running,
}

// プロセスを確実に終わらせる(決定ログ NA-1〜NA-4)。
// 終了の処理(ExitProcess)に入ったプロセスは、読み込まれた部品の片付けで止まり、スレッド 1 本だけで残ることがある。
// その状態では終了コードがもう決まっているため、.NET の Process.HasExited は「終わった」と答え、Process.Kill も何もしない。
// そのため、Windows の機能で「本当に消えたか」を確かめ、直接終わらせる
public static class ProcessEnder
{
    private const uint Terminate = 0x0001;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint StillActive = 259;
    private const uint WaitObject0 = 0;
    private const int ErrorInvalidParameter = 87;

    public static ProcessState GetState(int processId)
    {
        using var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, processId);
        if (handle.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() == ErrorInvalidParameter ? ProcessState.Gone : ProcessState.Running;
        }
        return GetState(handle);
    }

    private static ProcessState GetState(SafeProcessHandle handle)
    {
        if (WaitForSingleObject(handle, 0) == WaitObject0)
        {
            return ProcessState.Gone;
        }
        return GetExitCodeProcess(handle, out var code) && code != StillActive ? ProcessState.Exiting : ProcessState.Running;
    }

    // 本当に消えるまで待つ。消えたら true
    public static bool WaitUntilGone(int processId, TimeSpan timeout)
    {
        using var handle = OpenProcess(Synchronize, false, processId);
        return handle.IsInvalid
            ? Marshal.GetLastPInvokeError() == ErrorInvalidParameter
            : WaitForSingleObject(handle, (uint)timeout.TotalMilliseconds) == WaitObject0;
    }

    // 終了の処理に入ったまま grace の間に消えないものだけを終わらせる。ふつうに動いているものには触らない。終わらせたら true
    public static bool EndIfStuck(int processId, TimeSpan grace)
    {
        using var handle = OpenProcess(Terminate | QueryLimitedInformation | Synchronize, false, processId);
        return !handle.IsInvalid
            && GetState(handle) == ProcessState.Exiting
            && WaitForSingleObject(handle, (uint)grace.TotalMilliseconds) != WaitObject0
            && TerminateProcess(handle, 1)
            && WaitForSingleObject(handle, 5000) == WaitObject0;
    }

    // 動いているものも終わらせる(利用者に確かめたあとに使う)。消えたら true
    public static bool End(int processId, TimeSpan timeout)
    {
        using var handle = OpenProcess(Terminate | Synchronize, false, processId);
        if (handle.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() == ErrorInvalidParameter;
        }
        // 先に終わっていれば TerminateProcess は失敗するが、待てばすぐに「消えた」になる
        TerminateProcess(handle, 1);
        return WaitForSingleObject(handle, (uint)timeout.TotalMilliseconds) == WaitObject0;
    }

    // 名前が namePrefix で始まるほかのプロセス(更新に使う「〇〇.new」などを含む)のうち、終わりきらずに残っているものをすべて片付ける。
    // 片付けたプロセスの番号を返す
    public static IReadOnlyList<int> EndAllStuck(string namePrefix, TimeSpan grace)
    {
        var ended = new List<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id != Environment.ProcessId
                    && process.ProcessName.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase)
                    && EndIfStuck(process.Id, grace))
                {
                    ended.Add(process.Id);
                }
            }
        }
        return ended;
    }

    // 自分をすぐに終わらせる。読み込まれた部品の片付けを通らないので、そこで止まることがない。
    // 保存と後片付けがすべて終わってから呼ぶこと(このあとの処理は動かない)
    public static void EndSelf(int exitCode) => TerminateProcess(GetCurrentProcess(), (uint)exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
