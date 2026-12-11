using System.Data;
using System.Threading.Tasks;
using System.Diagnostics;
using MySql.Data.MySqlClient;

namespace TeamBalanceArma
{
    static class Match
    {
        private static readonly object BalanceLock = new object();
        private static Task balanceWrite = Task.FromResult(0);

        public static string QueueBalance(int side, decimal gap, decimal adjustment, decimal westScore, decimal eastScore)
        {
            if (side < -1 || side > 2)
                return "[-1]";

            var age = Stopwatch.StartNew();
            lock (BalanceLock)
            {
                balanceWrite = balanceWrite.ContinueWith(_ =>
                {
                    if (age.ElapsedMilliseconds < 75000 || side == -1)
                        SaveBalance(side, gap, adjustment, westScore, eastScore, age);
                }, TaskScheduler.Default);
            }
            return "[1]";
        }

        private static void SaveBalance(int side, decimal gap, decimal adjustment, decimal westScore, decimal eastScore, Stopwatch age)
        {
            try
            {
                using (var conn = new MySqlConnection(GlobalVariables.DbLocationAndDetails))
                using (var cmd = conn.CreateCommand())
                {
                    conn.Open();
                    int ageSeconds = (int)age.Elapsed.TotalSeconds;
                    if (ageSeconds >= 75 && side != -1)
                        return;

                    cmd.CommandText = @"INSERT INTO antistack_join_balance
                        (id, required_side, skill_minute_gap, skill_adjustment, west_effective_skill, east_effective_skill, sampled_at_utc)
                        VALUES (1, @side, @gap, @adjustment, @west, @east, TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP()))
                        ON DUPLICATE KEY UPDATE required_side = @side, skill_minute_gap = @gap,
                        skill_adjustment = @adjustment, west_effective_skill = @west, east_effective_skill = @east,
                        sampled_at_utc = TIMESTAMPADD(SECOND, -@age, UTC_TIMESTAMP())";
                    cmd.Parameters.AddWithValue("@side", side);
                    cmd.Parameters.AddWithValue("@gap", gap);
                    cmd.Parameters.AddWithValue("@adjustment", adjustment);
                    cmd.Parameters.AddWithValue("@west", westScore);
                    cmd.Parameters.AddWithValue("@east", eastScore);
                    cmd.Parameters.AddWithValue("@age", ageSeconds);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (MySqlException exception)
            {
                Log.Write("Could not publish AntiStack join balance: " + exception.Message, LogLevel.ERROR);
            }
        }

        public static string SaveMap(string map)
        {
            try
            {
                using (var conn = new MySql.Data.MySqlClient.MySqlConnection())
                {
                    conn.ConnectionString = GlobalVariables.DbLocationAndDetails;
                    conn.Open();

                    MySqlCommand cmd = new MySqlCommand();
                    cmd.Connection = conn;

                    cmd.CommandText = "set_map";
                    cmd.CommandType = CommandType.StoredProcedure;

                    cmd.Parameters.AddWithValue("@currentMap", map);
                    cmd.Parameters["@currentMap"].Direction = ParameterDirection.Input;

                    cmd.ExecuteNonQuery();
                    conn.Close();

                    Log.Write("Current map set! Map: " + map, LogLevel.INFO);

                    return "[1]";
                }
            }
            catch (MySqlException e)
            {
                Log.Write(e.Number + ", " + e.Message, LogLevel.ERROR);
                return "[-1]";
            }
        }

        public static string ConvertLongToMap(long mapId)
        {
            switch (mapId)
            {
                case 0: return "None";
                case 1: return "Chernarus";
                case 2: return "Takistan";

                default: return "None";
            }
        }

    }
}
