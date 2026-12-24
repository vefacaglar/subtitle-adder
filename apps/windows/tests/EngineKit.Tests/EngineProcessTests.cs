using System.Diagnostics;

namespace SubtitleAdder.EngineKit.Tests;

/// <summary>Priority of the engine process and what becomes of its children (the real engine starts llama-server).</summary>
public class EngineProcessTests
{
    private static ProcessPriorityClass PriorityOf(int pid)
    {
        using var process = Process.GetProcessById(pid);
        return process.PriorityClass;
    }

    [Theory]
    [InlineData("transcribe")]
    [InlineData("translate")]
    [InlineData("extract-audio")]
    public async Task LongRunsAndTheirChildrenRunBelowNormalPriority(string command)
    {
        var pidFile = Fake.TempPath("pid");
        var childFile = Fake.TempPath("child");
        var engine = Fake.Engine($"drain\npid {pidFile}\nchild {childFile}\nsleep 120000");
        using var cts = new CancellationTokenSource();
        var events = command switch
        {
            "transcribe" => engine.Transcribe(@"C:\v.mp4", Path.GetTempPath(), cancellationToken: cts.Token),
            "translate" => engine.Translate([new(1, 0, 1, "A")], "en", cancellationToken: cts.Token),
            _ => engine.ExtractAudio(@"C:\v.mp4", Path.GetTempPath(), cts.Token),
        };
        var consumer = Task.Run(() => Fake.Drain(events));
        var child = await Fake.ReadPid(childFile);
        Assert.Equal(ProcessPriorityClass.BelowNormal, PriorityOf(await Fake.ReadPid(pidFile)));
        Assert.Equal(ProcessPriorityClass.BelowNormal, PriorityOf(child));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consumer);
        Assert.True(await Fake.WaitUntilDead(child));
    }

    [Fact]
    public async Task ShortCommandsKeepTheAppsPriority()
    {
        var pidFile = Fake.TempPath("pid");
        var engine = Fake.Engine($"drain\npid {pidFile}\nsleep 30000");
        using var cts = new CancellationTokenSource();
        var models = engine.ModelsAsync(cts.Token);
        using var own = Process.GetCurrentProcess();
        Assert.Equal(own.PriorityClass, PriorityOf(await Fake.ReadPid(pidFile)));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => models);
    }

    [Fact]
    public async Task AnEngineThatDiesLeavesNoChildBehind()
    {
        var childFile = Fake.TempPath("child");
        var engine = Fake.Engine($"drain\norphan {childFile}\nexit 3");
        await Assert.ThrowsAsync<EngineException>(() => Fake.Drain(engine.Translate([new(1, 0, 1, "A")], "en")));
        Assert.True(await Fake.WaitUntilDead(await Fake.ReadPid(childFile)));
    }

    /// <summary>The system closes the handle when the app crashes, so closing it alone has to be enough.</summary>
    [Fact]
    public async Task ClosingTheJobKillsWhatIsStillRunning()
    {
        using var process = Process.Start(new ProcessStartInfo(Fake.Executable, "--sleep-child") { UseShellExecute = false, CreateNoWindow = true })!;
        using (var job = ProcessJob.TryAssign(process))
        {
            Assert.NotNull(job);
            Assert.False(process.HasExited);
        }
        Assert.True(await Fake.WaitUntilDead(process.Id));
    }
}
