using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using MySql.Data.MySqlClient;

namespace TeamBalanceArma
{
    internal static class BalanceDiagnostics
    {
        private static readonly object SnapshotLock = new object();
        private static Task pendingWrite = Task.FromResult(0);

        private static readonly object ActivityLock = new object();
        private static readonly List<(DateTimeOffset OccurredAt, object Payload)> RecentActivity =
            new List<(DateTimeOffset OccurredAt, object Payload)>();
        private static readonly Dictionary<long, (DateTimeOffset OccurredAt, object Payload)> PendingDisconnects =
            new Dictionary<long, (DateTimeOffset OccurredAt, object Payload)>();
        private static readonly TimeSpan DisconnectDelay = TimeSpan.FromMinutes(1);
        private static readonly Dictionary<long, DateTimeOffset> LastShownJoin = new Dictionary<long, DateTimeOffset>();
        private static readonly TimeSpan LockedJoinCooldown = TimeSpan.FromMinutes(1);
        private const int ActivityLimit = 25;

        private static readonly string[] Fields =
        {
            "required_side", "west_players", "east_players", "west_raw_skill", "east_raw_skill",
            "west_effective_skill", "east_effective_skill", "skill_minute_gap", "signed_adjustment",
            "skill_minute_weight", "headcount_modifier", "recommendation_queued"
        };

        internal static string RecordActivity(string command, DateTimeOffset now)
        {
            string[] parts = command.Split(new[] { ',' }, 5);
            if (parts.Length != 5)
                return "[-1]";

            string kind = parts[1];
            bool successfulJoin = kind == "joined" || kind == "rejoined";
            if (!(successfulJoin || kind == "disconnected" || kind == "denied" || kind == "denied-locked") ||
                !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long guid) || guid <= 0 ||
                !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int side) || (side != 1 && side != 2) ||
                !parts[4].StartsWith("[", StringComparison.Ordinal) || !parts[4].EndsWith("]", StringComparison.Ordinal))
                return "[-1]";

            lock (ActivityLock)
            {
                PublishDueDisconnects(now);
                if (successfulJoin)
                {
                    if (PendingDisconnects.Remove(guid) && kind == "rejoined")
                        return "[1]";

                    foreach (long expired in LastShownJoin.Where(entry => now - entry.Value >= LockedJoinCooldown)
                        .Select(entry => entry.Key).ToArray())
                    {
                        LastShownJoin.Remove(expired);
                    }

                    if (kind == "rejoined" && LastShownJoin.ContainsKey(guid))
                        return "[1]";

                    LastShownJoin[guid] = now;
                }

                var activity = (OccurredAt: now, Payload: (object)new
                {
                    Kind = kind,
                    Name = DecodeName(parts[4]),
                    Side = side,
                    UnixSeconds = now.ToUnixTimeSeconds()
                });
                if (kind == "disconnected")
                {
                    if (!PendingDisconnects.ContainsKey(guid))
                        PendingDisconnects.Add(guid, activity);
                }
                else
                {
                    AddPublishedActivity(activity);
                }
            }
            return "[1]";
        }

        private static void PublishDueDisconnects(DateTimeOffset now)
        {
            foreach (var pending in PendingDisconnects.Where(entry => now - entry.Value.OccurredAt >= DisconnectDelay).ToArray())
            {
                AddPublishedActivity(pending.Value);
                PendingDisconnects.Remove(pending.Key);
            }
        }

        private static void AddPublishedActivity((DateTimeOffset OccurredAt, object Payload) activity)
        {
            // Keep the original disconnect time and chronological order even though publication is delayed.
            int previous = RecentActivity.FindLastIndex(entry => entry.OccurredAt <= activity.OccurredAt);
            RecentActivity.Insert(previous + 1, activity);
            if (RecentActivity.Count > ActivityLimit)
                RecentActivity.RemoveAt(0);
        }

        private static object[] ReadRecentActivity(DateTimeOffset now)
        {
            lock (ActivityLock)
            {
                PublishDueDisconnects(now);
                return RecentActivity.Select(entry => entry.Payload).ToArray();
            }
        }

        public static string QueueSnapshot(string command)
        {
            decimal[] sample = null;
            Dictionary<long, (string Name, int Side)> roster = null;
            string[] ingameIds = null;
            decimal? supplyCompensation = null;
            if (command == "1005")
            {
                lock (ActivityLock)
                    PendingDisconnects.Clear();
            }
            else
            {
                string[] sections = command.Split(new[] { '|' }, 3);
                string[] parts = sections[0].Split(',');
                if (sections.Length >= 2)
                {
                    supplyCompensation = ParseSupplyCompensation(sections[1]);
                    roster = ParseRoster(sections[1]);
                }
                if (sections.Length == 3)
                    ingameIds = sections[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != Fields.Length + 1)
                    return "[-1]";

                sample = new decimal[Fields.Length];
                for (int i = 0; i < Fields.Length; i++)
                {
                    if (!decimal.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out sample[i]))
                        return "[-1]";
                }
                if (sample[0] < 0 || sample[0] > 2 || sample[0] != decimal.Truncate(sample[0]))
                    return "[-1]";
            }

            var age = Stopwatch.StartNew();
            lock (SnapshotLock)
            {
                pendingWrite = pendingWrite.ContinueWith(_ => SaveSnapshot(sample, roster, ingameIds, supplyCompensation, age), TaskScheduler.Default);
            }
            return "[1]";
        }

        private static void SaveSnapshot(decimal[] sample, Dictionary<long, (string Name, int Side)> roster, string[] ingameIds, decimal? supplyCompensation, Stopwatch age)
        {
            if (sample != null && age.Elapsed.TotalSeconds >= 75)
                return;

            try
            {
                using (var connection = new MySqlConnection(GlobalVariables.DbLocationAndDetails))
                using (var command = connection.CreateCommand())
                {
                    connection.Open();
                    if (sample == null)
                    {
                        command.CommandText = "UPDATE antistack_diagnostics SET sampled_at_utc = NULL, player_roster = NULL WHERE id = 1";
                    }
                    else
                    {
                        string rosterJson = null;
                        if (roster != null)
                        {
                            try
                            {
                                rosterJson = ReadRosterSkills(connection, roster, ingameIds, supplyCompensation);
                            }
                            catch (MySqlException exception)
                            {
                                Log.Write("Could not read AntiStack roster skills: " + exception.Message, LogLevel.ERROR);
                            }
                        }
                        int seconds = (int)age.Elapsed.TotalSeconds;
                        if (seconds >= 75)
                            return;

                        command.CommandText = @"INSERT INTO antistack_diagnostics
                            (id, required_side, west_players, east_players, west_raw_skill, east_raw_skill,
                             west_effective_skill, east_effective_skill, skill_minute_gap, signed_adjustment,
                             skill_minute_weight, headcount_modifier, recommendation_queued, player_roster, sampled_at_utc)
                            VALUES (1, @required_side, @west_players, @east_players, @west_raw_skill, @east_raw_skill,
                             @west_effective_skill, @east_effective_skill, @skill_minute_gap, @signed_adjustment,
                             @skill_minute_weight, @headcount_modifier, @recommendation_queued, @roster,
                             TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP()))
                            ON DUPLICATE KEY UPDATE required_side = @required_side, west_players = @west_players,
                             east_players = @east_players, west_raw_skill = @west_raw_skill, east_raw_skill = @east_raw_skill,
                             west_effective_skill = @west_effective_skill, east_effective_skill = @east_effective_skill,
                             skill_minute_gap = @skill_minute_gap, signed_adjustment = @signed_adjustment,
                             skill_minute_weight = @skill_minute_weight, headcount_modifier = @headcount_modifier,
                             recommendation_queued = @recommendation_queued, player_roster = @roster,
                             sampled_at_utc = TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP())";
                        for (int i = 0; i < Fields.Length; i++)
                            command.Parameters.AddWithValue("@" + Fields[i], sample[i]);
                        command.Parameters.AddWithValue("@age", seconds);
                        command.Parameters.AddWithValue("@roster", (object)rosterJson ?? DBNull.Value);
                    }
                    command.ExecuteNonQuery();
                }
            }
            catch (MySqlException exception)
            {
                Log.Write("Could not publish AntiStack diagnostics: " + exception.Message, LogLevel.ERROR);
            }
        }

        private static decimal? ParseSupplyCompensation(string payload)
        {
            // Older extensions skip this prefix because it has no roster name array.
            const string prefix = "supply=";
            if (!payload.StartsWith(prefix, StringComparison.Ordinal))
                return null;

            int end = payload.IndexOf(';');
            string value = end < 0 ? payload.Substring(prefix.Length) : payload.Substring(prefix.Length, end - prefix.Length);
            if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal percent)
                && percent >= -100 && percent <= 100)
                return percent;

            return null;
        }

        private static Dictionary<long, (string Name, int Side)> ParseRoster(string payload)
        {
            var roster = new Dictionary<long, (string Name, int Side)>();
            foreach (string entry in payload.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int nameStart = entry.IndexOf('[');
                if (nameStart <= 1 || entry[nameStart - 1] != ',' || !entry.EndsWith("]", StringComparison.Ordinal))
                    continue;

                string[] identity = entry.Substring(0, nameStart - 1).Split(',');
                if (identity.Length > 2 ||
                    !long.TryParse(identity[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
                    continue;

                int side = 0;
                if (identity.Length == 2 && (!int.TryParse(identity[1], out side) || (side != 1 && side != 2)))
                    continue;

                roster[id] = (DecodeName(entry.Substring(nameStart)), side);
            }
            return roster;
        }

        private static string DecodeName(string array)
        {
            string[] codes = array.Substring(1, array.Length - 2)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var name = new char[codes.Length];
            for (int i = 0; i < codes.Length; i++)
            {
                if (ushort.TryParse(codes[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort code))
                    name[i] = (char)code;
            }
            return new string(name);
        }

        private static string ReadRosterSkills(MySqlConnection connection, Dictionary<long, (string Name, int Side)> roster, string[] ingameIds, decimal? supplyCompensation)
        {
            var skills = new Dictionary<long, double>();
            if (roster.Count > 0)
            {
                using (var command = connection.CreateCommand())
                {
                    var parameters = new List<string>();
                    foreach (long id in roster.Keys)
                    {
                        string parameter = "@uid" + parameters.Count;
                        parameters.Add(parameter);
                        command.Parameters.AddWithValue(parameter, id);
                    }
                    command.CommandText = @"SELECT player_guid, SUM(score), COUNT(score)
                        FROM players WHERE score IS NOT NULL AND player_guid IN (" + string.Join(",", parameters) + @")
                        GROUP BY player_guid";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                            skills[reader.GetInt64(0)] = Player.CalculateSkill(reader.GetInt64(1), reader.GetInt64(2));
                    }
                }
            }

            var players = new List<object>();
            foreach (var player in roster)
            {
                double skill = skills.TryGetValue(player.Key, out double value) ? value : Player.CalculateSkill(0, 0);
                players.Add(new { Guid = player.Key.ToString(CultureInfo.InvariantCulture), Name = player.Value.Name, Skill = skill, Side = player.Value.Side });
            }
            int? trackedCount = null;
            if (ingameIds != null)
            {
                try
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT COUNT(DISTINCT player_guid) FROM players WHERE side IN ('WEST', 'EAST')";
                        trackedCount = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }
                }
                catch (MySqlException exception)
                {
                    Log.Write("Could not read the AntiStack tracked player count: " + exception.Message, LogLevel.ERROR);
                }
            }
            object[] activity = ReadRecentActivity(DateTimeOffset.UtcNow);

            return new JavaScriptSerializer().Serialize(new
            {
                Players = players,
                IngameIds = ingameIds,
                TrackedCount = trackedCount,
                LastFlushUnixSeconds = Players.LastPlayerListFlushUnixSeconds,
                Activity = activity,
                SignedSupplyCompensationPercent = supplyCompensation
            });
        }
    }
}
