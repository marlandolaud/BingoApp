using System.Collections.Concurrent;
using System.Text.Json;
using BingoBongo.Games;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BingoBongo.Tests;

/// <summary>
/// GameStore issues pg_notify inside each write transaction, before COMMIT. These tests make the
/// COMMIT itself fail in Postgres (a deferred constraint trigger, which runs at commit time) and
/// check that no notification is delivered, so a failed write never makes SSE streams reload.
/// </summary>
public class FailedCommitNotifyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string FailureMessage = "forced commit failure";

    public static TheoryData<string> Writes => new() { "draw", "reset", "autopilot" };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_whose_commit_fails_delivers_no_notification(string write)
    {
        var key = Guid.NewGuid();
        using var f = new BingoApiFactory();
        var client = f.CreateClient();
        var before = await StateOf(client, key); // creates the game row
        using var cts = new CancellationTokenSource(Timeout);
        await using var listener = await GameEventsListener.StartAsync(key, cts.Token);

        await using (var trigger = await CommitFailureTrigger.CreateAsync(key))
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(f, write, key, cts.Token));
            Assert.Contains(FailureMessage, ex.ToString());

            await Task.Delay(1000, cts.Token);
            Assert.Empty(listener.Received);
        }

        // The failed write left the game exactly as it was.
        var after = await StateOf(client, key);
        Assert.Equal(before.GetProperty("round").GetInt32(), after.GetProperty("round").GetInt32());
        Assert.Equal(before.GetProperty("numberOfDrew").GetInt32(), after.GetProperty("numberOfDrew").GetInt32());
        Assert.Equal(
            before.GetProperty("autoPilot").GetProperty("on").GetBoolean(),
            after.GetProperty("autoPilot").GetProperty("on").GetBoolean());

        // Control: with the trigger gone, the same write is delivered to this listener,
        // so the empty result above was not a listener that hears nothing.
        await RunAsync(f, write, key, cts.Token);
        await listener.WaitForFirstAsync(cts.Token);
    }

    private static async Task RunAsync(BingoApiFactory f, string write, Guid key, CancellationToken ct)
    {
        await using var scope = f.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<GameStore>();
        switch (write)
        {
            case "draw": await store.DrawAsync(key, ct); break;
            case "reset": await store.ResetAsync(key, ct); break;
            case "autopilot": await store.SetAutoPilotAsync(key, true, ct); break;
            default: throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    private static Task<JsonElement> StateOf(HttpClient client, Guid key) =>
        SseClient.GetJsonAsync(client, $"/State?GameKey={key}");

    /// <summary>
    /// A deferred constraint trigger on this one game's row: every write path updates the game
    /// row, and a deferred trigger runs during COMMIT, so the COMMIT fails and rolls back.
    /// Scoped by id (and uniquely named) so tests running in parallel are not affected.
    /// </summary>
    private sealed class CommitFailureTrigger : IAsyncDisposable
    {
        private readonly string _name;

        private CommitFailureTrigger(string name) => _name = name;

        public static async Task<CommitFailureTrigger> CreateAsync(Guid gameId)
        {
            var name = $"fail_commit_{gameId:N}";
            await ExecuteAsync($"""
                CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION '{FailureMessage}'; END $$;
                CREATE CONSTRAINT TRIGGER {name} AFTER UPDATE ON games
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW.id = '{gameId}') EXECUTE FUNCTION {name}();
                """);
            return new CommitFailureTrigger(name);
        }

        public async ValueTask DisposeAsync() =>
            await ExecuteAsync($"DROP TRIGGER {_name} ON games; DROP FUNCTION {_name}();");

        private static async Task ExecuteAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(PostgresFixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>A raw LISTEN game_events connection that records notifications for one game.</summary>
    private sealed class GameEventsListener : IAsyncDisposable
    {
        private readonly NpgsqlConnection _conn;
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;

        private GameEventsListener(NpgsqlConnection conn) => _conn = conn;

        public ConcurrentQueue<string> Received { get; } = new();

        public static async Task<GameEventsListener> StartAsync(Guid gameId, CancellationToken ct)
        {
            var conn = new NpgsqlConnection(PostgresFixture.ConnectionString);
            await conn.OpenAsync(ct);
            var listener = new GameEventsListener(conn);
            conn.Notification += (_, e) =>
            {
                if (e.Payload == gameId.ToString()) listener.Received.Enqueue(e.Payload);
            };
            await using (var cmd = new NpgsqlCommand("LISTEN game_events", conn))
            {
                await cmd.ExecuteNonQueryAsync(ct);
            }
            listener._loop = Task.Run(async () =>
            {
                while (!listener._stop.IsCancellationRequested) await conn.WaitAsync(listener._stop.Token);
            });
            return listener;
        }

        public async Task WaitForFirstAsync(CancellationToken ct)
        {
            while (Received.IsEmpty) await Task.Delay(20, ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Task.WhenAny(_loop);
            await _conn.DisposeAsync();
            _stop.Dispose();
        }
    }
}
