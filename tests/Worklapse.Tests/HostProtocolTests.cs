using Worklapse.Core.Hosting;
using Worklapse.Core.Platform;
using Worklapse.Core.Recording;

namespace Worklapse.Tests;

public class HostProtocolTests
{
    private static readonly RecordingSnapshot Recording = new(
        new RecorderStatus(RecorderState.Recording, new DateTimeOffset(2026, 11, 28, 14, 20, 5, TimeSpan.FromHours(-6)), 3, null),
        IsPaused: false, DeletedContentLeft: "the disk is full", EncodingProblem: null);

    /// <summary>One of every message, with values that would show a field written or read in the wrong place.</summary>
    public static TheoryData<HostMessage> Messages() => new(All);

    private static readonly HostMessage[] All =
    [
        new Hello(HostProtocol.Version, ClientRole.Window, 4242),
        new Hello(7, ClientRole.Launcher, 1),
        new Welcome(HostProtocol.Version, 99, KnowsPrimaryMonitor: false, CanPreview: true, CanReadScreens: false),
        new Show(ShowRequest.MainWindow, null),
        new Show(ShowRequest.Settings, "kwin-token-😀"),
        new Show(ShowRequest.Start, ""),
        new SettingsSaved(),
        new Quit(),
        new RecordingChanged(Recording),
        new RecordingChanged(new RecordingSnapshot(new RecorderStatus(RecorderState.Error, null, 0, "KWin isn't running"), true, null, "libaom failed")),
        new UpdatesChanged("0.1.5", false),
        new UpdatesChanged(null, true),
        new PastReadingChanged(1, 10, 20, 30, 40, null, 4),
        new PastReadingChanged(4, 0, 0, 0, 0, "the database is busy", 1),
        new ShowError("Worklapse closed unexpectedly", "Object reference not set", "It stopped at 12:00."),
        new MonitorsReply(5, []),
        new MonitorsReply(6, [
            new MonitorInfo(@"\\.\DISPLAY1", new PixelRect(-1920, 0, 1920, 1080), true) { StableId = "DEL-123/1" },
            new MonitorInfo("DP-2", new PixelRect(0, -200, 3440, 1440), false),
        ]),
        new ScreenReply(7, null),
        new SetPaused(true),
        new SetPaused(false),
        new UpdateNow(),
        new CapturesDeleted(true),
        new MainWindowClosed(),
        new Closing(),
        new PastReadingCommand(PastReadingAction.SetThreads, 6),
        new PastReadingCommand(PastReadingAction.Stop, 0),
        new GetMonitors(int.MaxValue),
        new CapturePrimary(-3),
        new PreviewDone(),
    ];

    [Theory]
    [MemberData(nameof(Messages))]
    public void EachMessageReadsBackAsWritten(HostMessage message)
    {
        using var stream = new MemoryStream();
        HostProtocol.Write(stream, message);
        stream.Position = 0;

        Assert.Equal(message, HostProtocol.Read(stream));
        Assert.Equal(stream.Length, stream.Position);
        Assert.Null(HostProtocol.Read(stream)); // the end, between messages
    }

    [Fact]
    public void AScreenCaptureReadsBackWithItsPixels()
    {
        var pixels = new byte[1920 * 1080 * 3 / 2];
        new Random(1).NextBytes(pixels);
        using var stream = new MemoryStream();
        HostProtocol.Write(stream, new ScreenReply(3, new CapturedScreen(pixels, 1920, 1080, 0xFEDCBA9876543210)));
        stream.Position = 0;

        var reply = Assert.IsType<ScreenReply>(HostProtocol.Read(stream));
        Assert.Equal(3, reply.RequestId);
        var screen = Assert.IsType<CapturedScreen>(reply.Screen);
        Assert.Equal((1920, 1080, 0xFEDCBA9876543210UL), (screen.Width, screen.Height, screen.Hash));
        Assert.Equal(pixels, screen.I420);
    }

    [Fact]
    public void TheLastCapturesTimeKeepsItsOffset()
    {
        using var stream = new MemoryStream();
        HostProtocol.Write(stream, new RecordingChanged(Recording));
        stream.Position = 0;

        var last = Assert.IsType<RecordingChanged>(HostProtocol.Read(stream)).Recording.Status.LastCapture!.Value;
        Assert.Equal(TimeSpan.FromHours(-6), last.Offset);
        Assert.Equal(Recording.Status.LastCapture!.Value.UtcDateTime, last.UtcDateTime);
    }

    [Fact]
    public void MessagesFollowEachOtherOnOneStream()
    {
        using var stream = new MemoryStream();
        foreach (var message in All)
            HostProtocol.Write(stream, message);
        stream.Position = 0;

        foreach (var message in All)
            Assert.Equal(message, HostProtocol.Read(stream));
        Assert.Null(HostProtocol.Read(stream));
    }

    [Fact]
    public void AStreamThatEndsInsideAMessageIsAnError()
    {
        using var whole = new MemoryStream();
        HostProtocol.Write(whole, new ShowError("a", "b", "c"));
        var bytes = whole.ToArray();

        Assert.Throws<EndOfStreamException>(() => HostProtocol.Read(new MemoryStream(bytes[..2])));
        Assert.Throws<EndOfStreamException>(() => HostProtocol.Read(new MemoryStream(bytes[..^1])));
    }

    [Theory]
    [InlineData(new byte[] { 1, 0, 0, 0, 200 })]          // no such message
    [InlineData(new byte[] { 0, 0, 0, 0 })]               // empty
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 1 })] // far too long
    [InlineData(new byte[] { 3, 0, 0, 0, 12, 1, 0 })]      // SetPaused with a byte too many
    [InlineData(new byte[] { 2, 0, 0, 0, 3, 9 })]          // Show of something there's no request for
    public void WhatIsntAMessageIsRefused(byte[] bytes)
    {
        Assert.Throws<InvalidDataException>(() => HostProtocol.Read(new MemoryStream(bytes)));
    }

    [Fact]
    public void ACountLargerThanTheMessageIsRefused()
    {
        using var stream = new MemoryStream();
        HostProtocol.Write(stream, new MonitorsReply(1, []));
        var bytes = stream.ToArray();
        bytes[^4] = 0xFF; // the count of monitors, now 255
        Assert.Throws<InvalidDataException>(() => HostProtocol.Read(new MemoryStream(bytes)));
    }
}

public class RecordingSnapshotTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 28, 14, 20, 0, TimeSpan.Zero);

    [Fact]
    public void TheTrayAndTheWindowsSayTheSame()
    {
        var settings = new Core.Settings.WorklapseSettings();
        var recording = new RecordingSnapshot(new RecorderStatus(RecorderState.Recording, At, 2, null), IsPaused: false);
        Assert.Equal("Worklapse — Recording", recording.TrayText);
        Assert.Equal("All monitors", recording.DetailText(settings));
        Assert.Equal("Pause Recording", recording.PauseText);
        Assert.Equal(Core.Tray.TrayBadge.Recording, recording.Badge);

        var paused = recording with { Status = recording.Status with { State = RecorderState.Paused }, IsPaused = true };
        Assert.Equal("Paused", paused.StateText);
        Assert.Equal("Resume Recording", paused.PauseText);
        Assert.Equal(Core.Tray.TrayBadge.Paused, paused.Badge);

        var failed = recording with { Status = new RecorderStatus(RecorderState.Error, At, 0, "disk full") };
        Assert.Equal("Not recording", failed.StateText);
        Assert.Equal(Core.Tray.TrayBadge.Error, failed.Badge);
    }

    [Fact]
    public void ResumedItSaysSoUntilTheRecorderTicks()
    {
        var resumed = new RecordingSnapshot(new RecorderStatus(RecorderState.Paused, At, 0, null), IsPaused: false);
        Assert.True(resumed.IsResuming);
        Assert.Equal("Resuming", resumed.StateText);
        Assert.Equal("", resumed.DetailText(new Core.Settings.WorklapseSettings()));
        Assert.Equal(Core.Tray.TrayBadge.None, resumed.Badge);
    }
}
