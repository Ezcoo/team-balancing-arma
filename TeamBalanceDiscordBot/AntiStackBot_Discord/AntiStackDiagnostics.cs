using Discord;
using Discord.Net;
using Discord.WebSocket;
using MySql.Data.MySqlClient;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace A2WASPDiscordBot_Windows_App
{
    internal static class AntiStackDiagnostics
    {
        private const string ChannelSetting = "antiStackDiagnosticsChannel";
        private const string PersistKey = "antistack_diagnostics";
        private const string Title = "ANTISTACK DIAGNOSTICS";
        private static int running;

        private sealed record Team(int Players, decimal RawSkill, decimal EffectiveSkill);
        private sealed record Sample(int Side, Team West, Team East, decimal Gap, decimal Adjustment,
            decimal Weight, decimal HeadcountModifier, bool RecommendationQueued, DateTimeOffset SampledAt);

        public static void Start(DiscordSocketClient client)
        {
            string setting = Environment.GetEnvironmentVariable(ChannelSetting);
            if (string.IsNullOrWhiteSpace(setting))
                return;

            if (!ulong.TryParse(setting, out ulong channelId) || channelId == 0
                || channelId == GlobalVariables.ConvertIDtoULong(GlobalVariables.GuildChannel1)
                || channelId == GlobalVariables.ConvertIDtoULong(GlobalVariables.NotifyChannel1))
            {
                Log.Write($"{ChannelSetting} must be a dedicated Discord text channel ID.", LogLevel.ERROR);
                return;
            }
            if (Interlocked.Exchange(ref running, 1) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (client.GetChannel(channelId) is SocketTextChannel channel)
                        await RunAsync(channel, client.CurrentUser.Id);
                    else
                        Log.Write($"Discord diagnostics channel {channelId} is unavailable.", LogLevel.ERROR);
                }
                catch (Exception exception)
                {
                    Log.Write("Discord diagnostics stopped: " + exception.Message, LogLevel.ERROR);
                }
                finally
                {
                    Interlocked.Exchange(ref running, 0);
                }
            });
        }

        private static async Task RunAsync(SocketTextChannel channel, ulong botId)
        {
            IUserMessage message = null;
            Sample previous = null;
            bool rendered = false;
            while (true)
            {
                try
                {
                    Sample sample = ReadSample();
                    if (message == null)
                    {
                        var embed = BuildEmbed(sample);
                        message = await FindMessageAsync(channel, botId);
                        if (message == null)
                        {
                            message = await channel.SendMessageAsync(embed: embed);
                            PersistedMessageLookup.Save(PersistKey, channel.Id, message.Id);
                            previous = sample;
                            rendered = true;
                        }
                    }

                    if (!rendered || sample != previous)
                    {
                        await message.ModifyAsync(change => change.Embed = BuildEmbed(sample));
                        previous = sample;
                        rendered = true;
                    }
                }
                catch (HttpException exception) when (exception.DiscordCode == DiscordErrorCode.UnknownMessage)
                {
                    message = null;
                    rendered = false;
                }
                catch (Exception exception)
                {
                    Log.Write("Could not update AntiStack diagnostics: " + exception.Message, LogLevel.ERROR);
                }
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }

        private static async Task<IUserMessage> FindMessageAsync(SocketTextChannel channel, ulong botId)
        {
            var permissions = channel.Guild.CurrentUser.GetPermissions(channel);
            if (!permissions.ViewChannel || !permissions.ReadMessageHistory)
                throw new InvalidOperationException("The diagnostics channel needs View Channel and Read Message History to reuse the existing message.");

            bool IsDiagnostics(IMessage candidate) =>
                candidate is IUserMessage && candidate.Author.Id == botId && candidate.Embeds.Any(embed => embed.Title == Title);

            var saved = await PersistedMessageLookup.TryGetAsync(PersistKey, channel);
            IUserMessage retained = IsDiagnostics(saved) ? saved : null;

            // Read the channel before posting. The saved ID is a fast recovery path even if history is incomplete.
            await foreach (var page in ((IMessageChannel)channel).GetMessagesAsync(limit: int.MaxValue))
            {
                foreach (var candidate in page.OrderByDescending(item => item.Id))
                {
                    if (!IsDiagnostics(candidate))
                        continue;
                    var existing = (IUserMessage)candidate;
                    if (retained == null)
                    {
                        retained = existing;
                    }
                    else if (existing.Id != retained.Id)
                    {
                        try
                        {
                            await existing.DeleteAsync();
                        }
                        catch (HttpException exception) when (exception.DiscordCode == DiscordErrorCode.UnknownMessage)
                        {
                            // It has already been removed.
                        }
                    }
                }
            }

            if (retained != null)
                PersistedMessageLookup.Save(PersistKey, channel.Id, retained.Id);
            return retained;
        }

        private static Sample ReadSample()
        {
            try
            {
                using var connection = new MySqlConnection(GlobalVariables.dbConnectionString);
                using var command = connection.CreateCommand();
                command.CommandText = @"SELECT required_side, west_players, east_players, west_raw_skill, east_raw_skill,
                    west_effective_skill, east_effective_skill, skill_minute_gap, signed_adjustment,
                    skill_minute_weight, headcount_modifier, recommendation_queued, sampled_at_utc
                    FROM antistack_diagnostics WHERE id = 1
                    AND sampled_at_utc >= UTC_TIMESTAMP() - INTERVAL 75 SECOND";
                connection.Open();
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    return null;

                return new Sample(reader.GetInt32(0),
                    new Team(reader.GetInt32(1), reader.GetDecimal(3), reader.GetDecimal(5)),
                    new Team(reader.GetInt32(2), reader.GetDecimal(4), reader.GetDecimal(6)),
                    reader.GetDecimal(7), reader.GetDecimal(8), reader.GetDecimal(9), reader.GetDecimal(10),
                    reader.GetInt32(11) == 1, new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)));
            }
            catch (MySqlException exception)
            {
                Log.Write("Could not read AntiStack diagnostics: " + exception.Message, LogLevel.ERROR);
                return null;
            }
        }

        private static Embed BuildEmbed(Sample sample)
        {
            var embed = new EmbedBuilder().WithTitle(Title);
            if (sample == null)
                return embed.WithDescription("Waiting for a fresh server snapshot.").Build();

            string side = sample.Side switch
            {
                1 => PlayerList.GetSideEmote(Side.WEST) + " **BLUFOR**",
                2 => PlayerList.GetSideEmote(Side.EAST) + " **OPFOR**",
                _ => "**Either side**"
            };
            return embed
                .WithDescription($"New joiners should pick {side}.")
                .AddField(PlayerList.GetSideEmote(Side.WEST) + " BLUFOR", FormatTeam(sample.West), inline: true)
                .AddField(PlayerList.GetSideEmote(Side.EAST) + " OPFOR", FormatTeam(sample.East), inline: true)
                .AddField("Balance calculation",
                    $"Skill-minute gap: {FormatTeamAmount(sample.Gap, "Tied")}\n" +
                    $"Skill adjustment: {FormatTeamAmount(sample.Adjustment, "None")}\n" +
                    $"Skill-minute weight: **{sample.Weight:0.####}**\n" +
                    $"Headcount modifier: **{sample.HeadcountModifier:0.##}**\n" +
                    $"Recommendation queued: **{(sample.RecommendationQueued ? "Yes" : "No")}**")
                .WithFooter("AntiStack server snapshot")
                .WithTimestamp(sample.SampledAt)
                .Build();
        }

        private static string FormatTeamAmount(decimal amount, string zeroLabel)
        {
            if (amount == 0)
                return $"**{zeroLabel}**";

            var (teamSide, teamName) = amount > 0 ? (Side.WEST, "BLUFOR") : (Side.EAST, "OPFOR");
            return $"{PlayerList.GetSideEmote(teamSide)} **{teamName}** · **+{Math.Abs(amount):0.#}**";
        }

        private static string FormatTeam(Team team) =>
            $"Players: **{team.Players}**\nRaw skill: **{team.RawSkill:0.#}**\nEffective skill: **{team.EffectiveSkill:0.#}**";
    }
}
