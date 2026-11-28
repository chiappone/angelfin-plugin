using System;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>Recording fake of the ISessionManager command surface.</summary>
public sealed class FakeSessionCommandSurface : ISessionCommandSurface
{
    public List<(string SessionId, GeneralCommand Command)> GeneralCommands { get; } = new();
    public List<(string SessionId, PlaystateRequest Request)> PlaystateCommands { get; } = new();
    public Exception? ThrowOnSend { get; set; }

    public Task SendGeneralCommand(string sessionId, GeneralCommand command, CancellationToken cancellationToken)
    {
        if (ThrowOnSend is not null)
        {
            throw ThrowOnSend;
        }

        GeneralCommands.Add((sessionId, command));
        return Task.CompletedTask;
    }

    public Task SendPlaystateCommand(string sessionId, PlaystateRequest request, CancellationToken cancellationToken)
    {
        if (ThrowOnSend is not null)
        {
            throw ThrowOnSend;
        }

        PlaystateCommands.Add((sessionId, request));
        return Task.CompletedTask;
    }
}

public class JellyfinPlaybackCommandAdapterTests
{
    private static JellyfinPlaybackCommandAdapter CreateAdapter(FakeSessionCommandSurface surface) =>
        new(surface, NullLogger<JellyfinPlaybackCommandAdapter>.Instance);

    [Fact]
    public void ExecuteMute_SendsMuteGeneralCommand()
    {
        var surface = new FakeSessionCommandSurface();
        var adapter = CreateAdapter(surface);

        adapter.ExecuteMute("sess-1");

        var cmd = Assert.Single(surface.GeneralCommands);
        Assert.Equal("sess-1", cmd.SessionId);
        Assert.Equal(GeneralCommandType.Mute, cmd.Command.Name);
        Assert.Empty(surface.PlaystateCommands);
    }

    [Fact]
    public void ExecuteUnmute_SendsUnmuteGeneralCommand()
    {
        var surface = new FakeSessionCommandSurface();
        var adapter = CreateAdapter(surface);

        adapter.ExecuteUnmute("sess-1");

        var cmd = Assert.Single(surface.GeneralCommands);
        Assert.Equal(GeneralCommandType.Unmute, cmd.Command.Name);
    }

    [Fact]
    public void ExecuteSeek_ConvertsMsToTicks_AndUsesSeekPlaystateCommand()
    {
        var surface = new FakeSessionCommandSurface();
        var adapter = CreateAdapter(surface);

        adapter.ExecuteSeek("sess-1", 17_085_00); // 17:08.5 in ms → 170,850,000 ticks

        var request = Assert.Single(surface.PlaystateCommands);
        Assert.Equal("sess-1", request.SessionId);
        Assert.Equal(PlaystateCommand.Seek, request.Request.Command);
        Assert.Equal(17_085_00L * 10_000, request.Request.SeekPositionTicks);
    }

    [Fact]
    public void AdapterErrors_AreSwallowed_AndDoNotThrow()
    {
        var surface = new FakeSessionCommandSurface { ThrowOnSend = new InvalidOperationException("no session") };
        var adapter = CreateAdapter(surface);

        adapter.ExecuteMute("sess-x");
        adapter.ExecuteUnmute("sess-x");
        adapter.ExecuteSeek("sess-x", 1000);

        Assert.Empty(surface.GeneralCommands);
        Assert.Empty(surface.PlaystateCommands);
    }
}
