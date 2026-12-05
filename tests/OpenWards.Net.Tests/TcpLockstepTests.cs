using System.Net;
using System.Net.Sockets;
using OpenWards.Content.Interface;
using OpenWards.Net.Lockstep;
using OpenWards.Net.Protocol;
using OpenWards.Net.Transport;
using OpenWards.Sim;
using OpenWards.Sim.Commands;
using OpenWards.Sim.Maps;

namespace OpenWards.Net.Tests;

public class TcpLockstepTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task TwoClientsStayInSyncOverLoopback()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var server = new LockstepServer(NewSimulation());

        // Seven ticks every 18 ms keeps the test short.
        server.SetSpeed(GameSpeed.Insane);
        using var runner = new ServerRunner(server, new TcpConnectionListener(IPAddress.Loopback, 0));

        using var a = new LockstepClient(await TcpConnection.ConnectAsync("127.0.0.1", runner.Port, cancellation), "Alice");
        using var b = new LockstepClient(await TcpConnection.ConnectAsync("127.0.0.1", runner.Port, cancellation), "Bob");

        await PumpUntil(() => a.IsJoined && b.IsJoined, cancellation, a, b);
        a.Submit(new SpawnHumanoidCommand(new(1, 1)));
        b.Submit(new SpawnHumanoidCommand(new(5, 5)));
        a.Submit(new WalkToCommand(1, new(6, 1)));

        // The server runs on its own clock and schedules a command at the tick it receives it,
        // which on a slow machine can be well past any fixed tick. Wait for the commands to have
        // run on both clients, then let both run on for a while from there.
        await PumpUntil(() => a.Simulation!.Entities.Count == 2 && b.Simulation!.Entities.Count == 2, cancellation, a, b);
        var target = Math.Max(a.Simulation!.Tick, b.Simulation!.Tick) + 128;
        await PumpUntil(() => a.Simulation.Tick >= target && b.Simulation!.Tick >= target, cancellation, a, b);

        Assert.Null(a.Problem);
        Assert.Null(b.Problem);
        Assert.Null(a.LastDesync);
        Assert.Null(b.LastDesync);
        Assert.Equal(2, a.Simulation.Entities.Count);
        Assert.Equal(2, b.Simulation!.Entities.Count);

        // Freeze the client that is ahead, bring the other to exactly the same tick, compare.
        var (ahead, behind) = a.Simulation.Tick >= b.Simulation!.Tick ? (a, b) : (b, a);
        var tick = ahead.Simulation!.Tick;
        var expected = ahead.Simulation.ComputeStateHash();
        await PumpUntil(() => behind.Simulation!.Tick == tick, cancellation, behind, maxTick: tick);

        Assert.Equal(expected, behind.Simulation!.ComputeStateHash());
    }

    [Fact]
    public async Task A_connection_may_be_disposed_twice()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var listener = new TcpConnectionListener(IPAddress.Loopback, 0);
        var connection = await TcpConnection.ConnectAsync("127.0.0.1", listener.Port, cancellation);

        connection.Dispose();
        connection.Dispose();

        Assert.False(connection.IsConnected);
    }

    [Fact]
    public async Task A_connection_fails_when_a_message_cannot_be_handled_for_any_reason()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = await TcpConnection.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, cancellation);
            using var server = TcpConnection.FromAccepted(
                await listener.AcceptTcpClientAsync(cancellation),
                _ => throw new ArgumentException("Not a message this test can decode."));

            client.Send(new ChatRequestMessage("hello"));
            await server.Reading.WaitAsync(Timeout, cancellation);

            Assert.False(server.IsConnected);
            Assert.Equal("Not a message this test can decode.", server.Error);
        }
        finally
        {
            listener.Stop();
            listener.Dispose();
        }
    }

    [Fact]
    public async Task Disposing_a_connection_is_not_an_error()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var listener = new TcpConnectionListener(IPAddress.Loopback, 0);
        var connection = await TcpConnection.ConnectAsync("127.0.0.1", listener.Port, cancellation);

        connection.Dispose();
        await connection.Reading.WaitAsync(Timeout, cancellation);

        Assert.False(connection.IsConnected);
        Assert.Null(connection.Error);
    }

    /// <summary>Processes messages and steps the given clients until the condition holds.</summary>
    private static async Task PumpUntil(Func<bool> condition, CancellationToken cancellation, LockstepClient first, LockstepClient? second = null, long maxTick = long.MaxValue)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the clients.");
            foreach (var client in second is null ? [first] : new[] { first, second })
            {
                client.ProcessMessages();
                Assert.Null(client.Problem);
                if (client.Simulation is { } simulation)
                {
                    client.StepAllowed((int)Math.Min(int.MaxValue, maxTick - simulation.Tick));
                }
            }

            await Task.Delay(1, cancellation);
        }
    }

    private static Simulation NewSimulation()
    {
        var map = new LevelMap(8, 8, playerCount: 2);
        for (var y = 0; y < map.Height; y++)
        {
            for (var x = 0; x < map.Width; x++)
            {
                ref var tile = ref map[x, y];
                tile.Set(TileFlags.Passable, true);
                tile.Set(TileFlags.CanTravelWest, x > 0);
                tile.Set(TileFlags.CanTravelEast, x < map.Width - 1);
                tile.Set(TileFlags.CanTravelNorth, y > 0);
                tile.Set(TileFlags.CanTravelSouth, y < map.Height - 1);
            }
        }

        return new Simulation(map, seed: 9);
    }
}
