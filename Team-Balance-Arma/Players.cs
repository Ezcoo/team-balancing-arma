using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using MySql.Data.MySqlClient;

namespace TeamBalanceArma
{
    public static class Players
    {
        private static readonly object RosterWriteLock = new object();
        private static Task rosterWrite = Task.CompletedTask;
        private static Task rosterReset = Task.CompletedTask;
        private static bool rosterReady = true;
        private static ConcurrentDictionary<long, Player> activePlayers = new ConcurrentDictionary<long, Player>();
        private static long lastPlayerListFlushUnixSeconds;

        internal static long LastPlayerListFlushUnixSeconds => Interlocked.Read(ref lastPlayerListFlushUnixSeconds);
        public static ConcurrentDictionary<long, Player> ActivePlayers => Volatile.Read(ref activePlayers);

        // Apply joins, disconnects and score writes in the order Arma submitted them.
        internal static void QueueRosterWrite(Action write, bool resetsRoster = false)
        {
            lock (RosterWriteLock)
            {
                rosterWrite = rosterWrite.ContinueWith(_ =>
                {
                    try
                    {
                        if (resetsRoster)
                            Volatile.Write(ref rosterReady, false);
                        write();
                    }
                    catch (Exception error)
                    {
                        Log.Write("AntiStack roster write failed: " + error, LogLevel.ERROR);
                    }
                }, TaskScheduler.Default);

                if (resetsRoster)
                    Volatile.Write(ref rosterReset, rosterWrite);
            }
        }

        internal static async Task<bool> WaitForRosterResetAsync()
        {
            await Volatile.Read(ref rosterReset).ConfigureAwait(false);
            return Volatile.Read(ref rosterReady);
        }

        public static string ListPlayersOnServer(List<long> playerUiDsAndSides)
        {
            if (playerUiDsAndSides.Count % 2 == 0)
                return "[-1]";

            var roster = new Dictionary<long, Side>();
            for (int i = 1; i < playerUiDsAndSides.Count; i += 2)
            {
                long guid = playerUiDsAndSides[i];
                if (guid <= 0 || !TryReadSide(playerUiDsAndSides[i + 1], out Side side))
                    return "[-1]";

                if (!roster.ContainsKey(guid))
                    roster.Add(guid, side);
            }

            QueueRosterWrite(() => ReplaceRoster(roster));
            return "[1]";
        }

        public static void FlushSideInfoOfAllPlayers()
        {
            QueueRosterWrite(() => ReplaceRoster(new Dictionary<long, Side>()), resetsRoster: true);
        }

        private static void ReplaceRoster(Dictionary<long, Side> roster)
        {
            var nextPlayers = new ConcurrentDictionary<long, Player>();
            var currentPlayers = ActivePlayers;
            foreach (long guid in roster.Keys)
            {
                if (!currentPlayers.TryGetValue(guid, out Player player))
                    player = new Player(guid);

                nextPlayers.TryAdd(guid, player);
            }

            using (var connection = new MySqlConnection(GlobalVariables.DbLocationAndDetails))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                {
                    using (var command = new MySqlCommand("flush_players", connection, transaction))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.ExecuteNonQuery();
                    }

                    foreach (var entry in roster)
                    {
                        if (Player.StoreSideToDatabase(connection, transaction, entry.Key, entry.Value) == 0)
                            throw new InvalidOperationException("Could not restore the side for player " + entry.Key);
                    }

                    transaction.Commit();
                }
            }

            foreach (var entry in roster)
                nextPlayers[entry.Key].Side = entry.Value;

            Volatile.Write(ref activePlayers, nextPlayers);
            Volatile.Write(ref rosterReady, true);
            Interlocked.Exchange(ref lastPlayerListFlushUnixSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Log.Write("AntiStack roster refreshed with " + roster.Count + " players.", LogLevel.DEBUG);
        }

        public static string ClearHeadlessSide(long guid)
        {
            QueueRosterWrite(() =>
            {
                using (var connection = new MySqlConnection(GlobalVariables.DbLocationAndDetails))
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"UPDATE players SET side = NULL
                        WHERE player_guid = @guid AND side IN ('WEST', 'EAST')";
                    command.Parameters.AddWithValue("@guid", guid);
                    connection.Open();
                    command.ExecuteNonQuery();
                }

                ActivePlayers.TryRemove(guid, out _);
            });
            return "[1]";
        }

        public static string StoreSideOfPlayer(List<long> arguments)
        {
            if (arguments.Count != 3 || arguments[1] <= 0 || !TryReadSide(arguments[2], out Side side))
                return "[-1]";

            long guid = arguments[1];
            QueueRosterWrite(() =>
            {
                Player player = ActivePlayers.GetOrAdd(guid, id => new Player(id));
                using (var connection = new MySqlConnection(GlobalVariables.DbLocationAndDetails))
                {
                    connection.Open();
                    Player.StoreSideToDatabase(connection, null, guid, side);
                }

                player.Side = side;
                Log.Write("Stored AntiStack side " + side + " for player " + guid + ".", LogLevel.VERBOSE);
            });
            return "[1]";
        }

        private static bool TryReadSide(long number, out Side side)
        {
            switch (number)
            {
                case 0:
                    side = Side.NONE;
                    return true;
                case 1:
                    side = Side.WEST;
                    return true;
                case 2:
                    side = Side.EAST;
                    return true;
                default:
                    side = Side.NONE;
                    return false;
            }
        }
    }
}
