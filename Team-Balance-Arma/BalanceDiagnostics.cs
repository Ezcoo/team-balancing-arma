using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using MySql.Data.MySqlClient;

namespace TeamBalanceArma
{
    internal static class BalanceDiagnostics
    {
        private static readonly object SnapshotLock = new object();
        private static Task pendingWrite = Task.FromResult(0);

        private static readonly string[] Fields =
        {
            "required_side", "west_players", "east_players", "west_raw_skill", "east_raw_skill",
            "west_effective_skill", "east_effective_skill", "skill_minute_gap", "signed_adjustment",
            "skill_minute_weight", "headcount_modifier", "recommendation_queued"
        };

        public static string QueueSnapshot(string command)
        {
            decimal[] sample = null;
            if (command != "1005")
            {
                string[] parts = command.Split(',');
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
                pendingWrite = pendingWrite.ContinueWith(_ => SaveSnapshot(sample, age), TaskScheduler.Default);
            }
            return "[1]";
        }

        private static void SaveSnapshot(decimal[] sample, Stopwatch age)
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
                        command.CommandText = "UPDATE antistack_diagnostics SET sampled_at_utc = NULL WHERE id = 1";
                    }
                    else
                    {
                        int seconds = (int)age.Elapsed.TotalSeconds;
                        if (seconds >= 75)
                            return;

                        command.CommandText = @"INSERT INTO antistack_diagnostics
                            (id, required_side, west_players, east_players, west_raw_skill, east_raw_skill,
                             west_effective_skill, east_effective_skill, skill_minute_gap, signed_adjustment,
                             skill_minute_weight, headcount_modifier, recommendation_queued, sampled_at_utc)
                            VALUES (1, @required_side, @west_players, @east_players, @west_raw_skill, @east_raw_skill,
                             @west_effective_skill, @east_effective_skill, @skill_minute_gap, @signed_adjustment,
                             @skill_minute_weight, @headcount_modifier, @recommendation_queued,
                             TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP()))
                            ON DUPLICATE KEY UPDATE required_side = @required_side, west_players = @west_players,
                             east_players = @east_players, west_raw_skill = @west_raw_skill, east_raw_skill = @east_raw_skill,
                             west_effective_skill = @west_effective_skill, east_effective_skill = @east_effective_skill,
                             skill_minute_gap = @skill_minute_gap, signed_adjustment = @signed_adjustment,
                             skill_minute_weight = @skill_minute_weight, headcount_modifier = @headcount_modifier,
                             recommendation_queued = @recommendation_queued,
                             sampled_at_utc = TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP())";
                        for (int i = 0; i < Fields.Length; i++)
                            command.Parameters.AddWithValue("@" + Fields[i], sample[i]);
                        command.Parameters.AddWithValue("@age", seconds);
                    }
                    command.ExecuteNonQuery();
                }
            }
            catch (MySqlException exception)
            {
                Log.Write("Could not publish AntiStack diagnostics: " + exception.Message, LogLevel.ERROR);
            }
        }
    }
}
