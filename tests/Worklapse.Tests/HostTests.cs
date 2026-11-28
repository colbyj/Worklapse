using Worklapse.Core.Hosting;
using Worklapse.Core.Platform;

namespace Worklapse.Tests;

public class CommandLoopTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Runs the loop on a thread of its own, as the host's main thread does.</summary>
    private static Thread RunOnThread(CommandLoop loop)
    {
        var thread = new Thread(loop.Run) { IsBackground = true };
        thread.Start();
        return thread;
    }

    [Fact]
    public void ActionsRunOneAtATimeInTheOrderPostedOnTheLoopsThread()
    {
        var loop = new CommandLoop();
        var ran = new List<int>();
        var threads = new HashSet<int>();
        for (var i = 0; i < 1000; i++)
        {
            var n = i;
            loop.Post(() =>
            {
                ran.Add(n);
                threads.Add(Environment.CurrentManagedThreadId);
            });
        }
        loop.Exit();
        loop.Run();

        Assert.Equal(Enumerable.Range(0, 1000), ran);
        Assert.Equal([Environment.CurrentManagedThreadId], threads);
    }

    [Fact]
    public void PostsFromManyThreadsAllRun()
    {
        var loop = new CommandLoop();
        var thread = RunOnThread(loop);
        var count = 0;
        Parallel.For(0, 2000, TestContext.Current.CancellationToken.ToOptions(), _ => loop.Post(() => count++));
        var done = new ManualResetEventSlim();
        loop.Post(done.Set);
        Assert.True(done.Wait(Patience, TestContext.Current.CancellationToken));
        Assert.Equal(2000, count); // not interlocked: one thread ran them all
        loop.Exit();
        Assert.True(thread.Join(Patience));
    }

    [Fact]
    public void AnAwaitInAnActionComesBackToTheLoop()
    {
        var loop = new CommandLoop();
        int? loopThread = null, afterAwait = null;
        var onLoop = false;
        loop.Post(async () =>
        {
            loopThread = Environment.CurrentManagedThreadId;
            await Task.Delay(20);
            afterAwait = Environment.CurrentManagedThreadId;
            onLoop = loop.IsOnLoop && SynchronizationContext.Current == loop.Context;
            loop.Exit();
        });
        var thread = RunOnThread(loop);

        Assert.True(thread.Join(Patience));
        Assert.Equal(loopThread, afterAwait);
        Assert.True(onLoop);
    }

    [Fact]
    public void AnActionThatThrowsDoesntStopTheLoop()
    {
        var loop = new CommandLoop();
        var after = false;
        loop.Post(() => throw new InvalidOperationException("a bug"));
        loop.Post(() => after = true);
        loop.Exit();
        loop.Run();
        Assert.True(after);
    }

    [Fact]
    public void ExitRunsWhatWasQueuedAndDropsWhatComesAfter()
    {
        var loop = new CommandLoop();
        var ran = new List<string>();
        loop.Post(() => ran.Add("before"));
        loop.Post(() =>
        {
            loop.Exit();
            Assert.False(loop.Post(() => ran.Add("after exit")));
        });
        loop.Post(() => ran.Add("queued before exit"));
        loop.Run();

        Assert.Equal(["before", "queued before exit"], ran);
        Assert.False(loop.Post(() => ran.Add("after the loop")));
        Assert.False(loop.IsOnLoop);
    }

    [Fact]
    public async Task InvokeAsyncEndsWithTheActionEvenWhenTheActionEndsTheLoop()
    {
        var loop = new CommandLoop();
        var thread = RunOnThread(loop);
        var closedDown = false;

        // As the session's end does: the tray's thread waits for the host to close down, and closing down ends the loop.
        await loop.InvokeAsync(async () =>
        {
            await Task.Delay(20);
            closedDown = true;
            loop.Exit();
        }).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.True(closedDown);
        Assert.True(thread.Join(Patience));
        await Assert.ThrowsAsync<TaskCanceledException>(() => loop.InvokeAsync(() => Task.CompletedTask));
    }

    [Fact]
    public async Task InvokeAsyncPassesOnAFailure()
    {
        var loop = new CommandLoop();
        var thread = RunOnThread(loop);
        var failing = loop.InvokeAsync(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("couldn't close");
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.WaitAsync(Patience, TestContext.Current.CancellationToken));
        Assert.Equal("couldn't close", error.Message);
        loop.Exit();
        Assert.True(thread.Join(Patience));
    }

    [Fact]
    public void SendOnTheContextWaitsForTheLoop()
    {
        var loop = new CommandLoop();
        var thread = RunOnThread(loop);
        var ranOn = 0;
        loop.Context.Send(_ => ranOn = Environment.CurrentManagedThreadId, null);
        Assert.Equal(thread.ManagedThreadId, ranOn);
        loop.Exit();
        Assert.True(thread.Join(Patience));
    }
}

/// <summary>The host's socket, with a real Unix domain socket: the server, its clients, and the messages between them.</summary>
public class HostServerTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // Short: a Unix socket's path is limited to 108 bytes.
    private readonly string _path = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", $"wl-test-{Guid.NewGuid():N}"[..20] + ".sock");
    private readonly CommandLoop _loop = new();
    private readonly Thread _loopThread;
    private readonly List<string> _events = []; // on the loop
    private readonly List<HostPeer> _peers = [];
    private HostServer? _server;

    public HostServerTests()
    {
        _loopThread = new Thread(_loop.Run) { IsBackground = true };
        _loopThread.Start();
    }

    public void Dispose()
    {
        _server?.Dispose();
        _loop.Exit();
        _loopThread.Join(Patience);
    }

    /// <summary>A host that echoes requests the way the real one answers them, and logs what happens, in order.</summary>
    private HostServer Serve(Func<Welcome>? welcome = null) => _server = new HostServer(_path,
        welcome ?? (() => new Welcome(HostProtocol.Version, Environment.ProcessId, true, true, false)),
        action => _loop.Post(action),
        peer =>
        {
            _peers.Add(peer);
            _events.Add($"connected {peer.Role} {peer.ProcessId}");
        },
        (peer, message) =>
        {
            _events.Add($"{peer.Role}: {message}");
            if (message is GetMonitors request)
                peer.Send(new MonitorsReply(request.RequestId, [new MonitorInfo("DP-1", new PixelRect(0, 0, 1920, 1080), true)]));
            if (message is CapturePrimary capture)
                peer.Send(new ScreenReply(capture.RequestId, new CapturedScreen(new byte[3 * 2 * 3 / 2], 3, 2, 42)));
        },
        peer => _events.Add($"gone {peer.Role}"));

    /// <summary>What the loop has logged, once it has caught up with what came before.</summary>
    private List<string> Events()
    {
        var done = new ManualResetEventSlim();
        Thread.Sleep(100); // the connections' threads post what they read
        _loop.Post(done.Set);
        Assert.True(done.Wait(Patience));
        var events = new List<string>();
        _loop.Context.Send(_ => events.AddRange(_events), null);
        return events;
    }

    private static bool WaitFor(Func<bool> condition) => SpinWait.SpinUntil(condition, Patience);

    [Fact]
    public void AClientSaysHelloAndGetsTheHostsWelcome()
    {
        Serve(() => new Welcome(HostProtocol.Version, 1234, KnowsPrimaryMonitor: false, CanPreview: true, CanReadScreens: true));
        using var client = HostClient.Connect(_path, ClientRole.Window, Patience);

        Assert.NotNull(client);
        Assert.Equal(new Welcome(HostProtocol.Version, 1234, false, true, true), client.Welcome);
        Assert.True(WaitFor(() => Events().Contains($"connected Window {Environment.ProcessId}")));
    }

    [Fact]
    public void MessagesArriveOnTheLoopInOrderAndTheGoingIsLast()
    {
        Serve();
        var client = HostClient.Connect(_path, ClientRole.Window, Patience)!;
        client.Start(_ => { }, () => { });
        Assert.True(client.Send(new SetPaused(true)));
        Assert.True(client.Send(new SettingsSaved()));
        Assert.True(client.Send(new CapturesDeleted(false)));
        client.Dispose();

        Assert.True(WaitFor(() => Events().Contains("gone Window")));
        Assert.Equal([
            $"connected Window {Environment.ProcessId}",
            "Window: SetPaused { Paused = True }",
            "Window: SettingsSaved { }",
            "Window: CapturesDeleted { StagedSegmentsAffected = False }",
            "gone Window",
        ], Events());
    }

    [Fact]
    public async Task ARequestGetsItsOwnReplyWhileOtherMessagesGoToTheReceiver()
    {
        Serve();
        var received = new List<HostMessage>();
        using var client = HostClient.Connect(_path, ClientRole.Window, Patience)!;
        client.Start(message => { lock (received) received.Add(message); }, () => { });
        Assert.True(WaitFor(() => _peers.Count == 1));
        _peers[0].Send(new Show(ShowRequest.Settings, null));

        // Two at once, from two threads, as the preview's thread and the UI thread can.
        var screens = Task.Run(() => client.Request(id => new CapturePrimary(id), Patience), TestContext.Current.CancellationToken);
        var monitors = client.Request(id => new GetMonitors(id), Patience);

        var reply = Assert.IsType<MonitorsReply>(monitors);
        Assert.Equal("DP-1", Assert.Single(reply.Monitors).DeviceName);
        Assert.Equal(42UL, Assert.IsType<ScreenReply>(await screens).Screen!.Hash);
        Assert.True(WaitFor(() => { lock (received) return received.Count == 1; }));
        Assert.Equal(new Show(ShowRequest.Settings, null), received[0]);
    }

    [Fact]
    public void WhenTheHostGoesTheClientHearsOfItAndARequestReturnsNothing()
    {
        Serve();
        var closed = new ManualResetEventSlim();
        using var client = HostClient.Connect(_path, ClientRole.Window, Patience)!;
        client.Start(_ => { }, closed.Set);
        Assert.True(WaitFor(() => _peers.Count == 1));

        _peers[0].Close();

        Assert.True(closed.Wait(Patience, TestContext.Current.CancellationToken));
        Assert.Null(client.Request(id => new GetMonitors(id), Patience));
        Assert.False(client.Send(new Quit()));
    }

    [Fact]
    public void AHostOfAnotherVersionIsntUsed()
    {
        Serve(() => new Welcome(HostProtocol.Version + 1, 1, true, true, true));
        Assert.Null(HostClient.Connect(_path, ClientRole.Launcher, Patience));
    }

    [Fact]
    public void AClientOfAnotherVersionGetsTheWelcomeAndIsHungUpOn()
    {
        Serve();
        using (var stream = HostEndpoint.Connect(_path, Patience)!)
        {
            HostProtocol.Write(stream, new Hello(HostProtocol.Version + 1, ClientRole.Window, 1));
            Assert.Equal(HostProtocol.Version, Assert.IsType<Welcome>(HostProtocol.Read(stream)).Version);
            Assert.Null(HostProtocol.Read(stream));
        }
        Assert.DoesNotContain(Events(), e => e.StartsWith("connected"));
    }

    [Fact]
    public void ASecondStartsShowReachesTheHost()
    {
        Serve();
        using (var launcher = HostClient.Connect(_path, ClientRole.Launcher, Patience)!)
            Assert.True(launcher.Send(new Show(ShowRequest.MainWindow, "token")));

        Assert.True(WaitFor(() => Events().Contains("gone Launcher")));
        Assert.Contains("Launcher: Show { What = MainWindow, ActivationToken = token }", Events());
    }

    [Fact]
    public async Task ConnectingWaitsForAHostThatIsStarting()
    {
        var connecting = Task.Run(() => HostClient.Connect(_path, ClientRole.Launcher, Patience), TestContext.Current.CancellationToken);
        Thread.Sleep(300);
        Serve();
        using var client = await connecting;
        Assert.NotNull(client);
    }

    [Fact]
    public void WithNoHostConnectingGivesUp()
    {
        Assert.Null(HostClient.Connect(_path, ClientRole.Launcher, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void ASocketLeftByACrashedHostIsReplaced()
    {
        File.WriteAllText(_path, "left behind");
        Serve();
        using var client = HostClient.Connect(_path, ClientRole.Window, Patience);
        Assert.NotNull(client);
    }

    [Fact]
    public void ASecondServerDoesntTakeTheSocketOfOneListening()
    {
        Serve();
        Assert.Throws<IOException>(() => HostEndpoint.Listen(_path));
        using var client = HostClient.Connect(_path, ClientRole.Window, Patience);
        Assert.NotNull(client);
    }

    [Fact]
    public void SomethingThatIsntWorklapseIsHungUpOn()
    {
        Serve();
        using (var stream = HostEndpoint.Connect(_path, Patience)!)
        {
            stream.Write([5, 0, 0, 0, 1, 2, 3, 4, 5]); // a Hello too short to read
            Assert.Equal(-1, stream.ReadByte());
        }
        Assert.DoesNotContain(Events(), e => e.StartsWith("connected"));
    }
}

internal static class CancellationTokenExtensions
{
    public static ParallelOptions ToOptions(this CancellationToken token) => new() { CancellationToken = token };
}
