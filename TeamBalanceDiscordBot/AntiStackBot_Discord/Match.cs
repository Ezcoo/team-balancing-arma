using A2WASPDiscordBot_Windows_App;
using MySql.Data.MySqlClient;
using System;
using System.Data;

namespace AntiStackBot_Discord
{
    static class Match
    {
        public static int? GetRequiredJoinSide()
        {
            try
            {
                using (var conn = new MySqlConnection(GlobalVariables.dbConnectionString))
                using (var cmd = conn.CreateCommand())
                {
                    conn.Open();
                    cmd.CommandText = @"SELECT required_side
                        FROM antistack_join_balance WHERE id = 1 AND required_side BETWEEN 0 AND 2
                        AND sampled_at_utc >= UTC_TIMESTAMP() - INTERVAL 75 SECOND";
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                            return reader.GetInt32(0);
                    }
                }
            }
            catch (MySqlException exception)
            {
                Log.Write("Could not read AntiStack join balance: " + exception.Message, LogLevel.ERROR);
            }
            return null;
        }

        public static string GetMap()
        {
            string map = "None";
            try
            {
                using (var conn = new MySql.Data.MySqlClient.MySqlConnection())
                {
                    conn.ConnectionString = GlobalVariables.dbConnectionString;
                    conn.Open();

                    MySqlCommand cmd = new MySqlCommand();
                    cmd.Connection = conn;

                    cmd.CommandText = "get_map";
                    cmd.CommandType = CommandType.StoredProcedure;

                    cmd.Parameters.Add("@currentMapOut", MySqlDbType.String);
                    cmd.Parameters["@currentMapOut"].Direction = ParameterDirection.Output;

                    cmd.ExecuteNonQuery();

                    map = Convert.ToString(cmd.Parameters["@currentMapOut"].Value);

                    conn.Close();

                    return map;
                }
            }
            catch (MySqlException e)
            {
                Log.Write(e.Number + ", " + e.Message, LogLevel.ERROR);
                map = "None";
            }

            return map;
        }
    }
}
