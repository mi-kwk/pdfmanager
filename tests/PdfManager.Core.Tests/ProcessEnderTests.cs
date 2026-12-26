using System.Diagnostics;
using System.Text;
using PdfManager.Core.Update;

namespace PdfManager.Core.Tests;

// 決定ログ NA-1〜NA-4: 終了の最後の段階で止まったプロセスを見つけて片付ける
public sealed class ProcessEnderTests
{
    // 終了の処理(ExitProcess)に入ったあと、部品の片付けの中で止まり続けるプロセスを作る(FLS の後片付けとして Sleep(無限) を呼ばせる)
    private const string StuckScript = """
        $k = Add-Type -PassThru -Name K -MemberDefinition '
        [DllImport("kernel32")] public static extern IntPtr GetModuleHandle(string n);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr m, string n);
        [DllImport("kernel32")] public static extern uint FlsAlloc(IntPtr f);
        [DllImport("kernel32")] public static extern bool FlsSetValue(uint i, IntPtr v);
        [DllImport("kernel32")] public static extern void ExitProcess(uint c);
        public static void Stick() { FlsSetValue(FlsAlloc(GetProcAddress(GetModuleHandle("kernel32.dll"), "Sleep")), new IntPtr(0xFFFFFFFFL)); ExitProcess(0); }'
        $k::Stick()
        """;

    private static Process StartPowerShell(string script) => Process.Start(new ProcessStartInfo("powershell.exe",
        $"-NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}")
    { UseShellExecute = false, CreateNoWindow = true })!;

    private static async Task WaitForState(int id, ProcessState expected)
    {
        for (var i = 0; i < 300 && ProcessEnder.GetState(id) != expected; i++)
        {
            await Task.Delay(100);
        }
        Assert.Equal(expected, ProcessEnder.GetState(id));
    }

    [Fact]
    public async Task EndIfStuck_EndsProcessStuckWhileExiting()
    {
        using var process = StartPowerShell(StuckScript);
        try
        {
            await WaitForState(process.Id, ProcessState.Exiting);
            Assert.False(ProcessEnder.WaitUntilGone(process.Id, TimeSpan.FromMilliseconds(500)));

            Assert.True(ProcessEnder.EndIfStuck(process.Id, TimeSpan.FromMilliseconds(200)));

            Assert.Equal(ProcessState.Gone, ProcessEnder.GetState(process.Id));
            Assert.True(ProcessEnder.WaitUntilGone(process.Id, TimeSpan.Zero));
        }
        finally
        {
            ProcessEnder.End(process.Id, TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void EndIfStuck_LeavesRunningProcessAlone_AndEndStopsIt()
    {
        using var process = StartPowerShell("Start-Sleep 120");
        try
        {
            Assert.Equal(ProcessState.Running, ProcessEnder.GetState(process.Id));
            Assert.False(ProcessEnder.EndIfStuck(process.Id, TimeSpan.Zero));
            Assert.Equal(ProcessState.Running, ProcessEnder.GetState(process.Id));
        }
        finally
        {
            Assert.True(ProcessEnder.End(process.Id, TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(ProcessState.Gone, ProcessEnder.GetState(process.Id));
    }
}
