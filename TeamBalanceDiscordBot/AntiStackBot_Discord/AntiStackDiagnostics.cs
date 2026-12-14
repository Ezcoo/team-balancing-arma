using Discord;
using Discord.Net;
using Discord.WebSocket;
using MySql.Data.MySqlClient;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace A2WASPDiscordBot_Windows_App
{
    internal static class AntiStackDiagnostics
    {
        private const string ChannelSetting = "antiStackDiagnosticsChannel";
        private const string PersistKey = "antistack_diagnostics";
        private const string Title = "ANTISTACK DIAGNOSTICS";
        private const string RosterKey = "antistack_player_skills";
        private const string RosterTitle = "ANTISTACK PLAYER SKILLS";
        private static int running;

        private sealed record Team(int Players, decimal RawSkill, decimal EffectiveSkill);
        private sealed record Sample(int Side, Team West, Team East, decimal Gap, decimal Adjustment,
            decimal Weight, decimal HeadcountModifier, bool RecommendationQueued, DateTimeOffset SampledAt, string Roster);

        private sealed class DiagnosticMessage
        {
            public IUserMessage Message { get; set; }
            public string LastContent { get; set; }
        }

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
            var balance = new DiagnosticMessage();
            var roster = new DiagnosticMessage();
            var warnings = new DiagnosticsWarnings();
            DateTimeOffset nextCleanup = DateTimeOffset.UtcNow;
            while (true)
            {
                Sample sample = ReadSample();
                await UpdateMessageAsync(channel, botId, balance, PersistKey, Title,
                    sample?.SampledAt.ToString("O") ?? "", () => BuildEmbed(sample));
                await UpdateMessageAsync(channel, botId, roster, RosterKey, RosterTitle,
                    sample?.Roster ?? "", () => BuildRosterEmbed(sample?.Roster));
                await PublishWarningsAsync(channel, warnings.Observe(sample?.SampledAt, sample?.Roster, DateTimeOffset.UtcNow));
                if (DateTimeOffset.UtcNow >= nextCleanup)
                {
                    await NotificationMessageCleanup.SweepAsync();
                    nextCleanup = DateTimeOffset.UtcNow.AddSeconds(30);
                }
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }

        private static async Task PublishWarningsAsync(SocketTextChannel channel, string[] lines)
        {
            if (lines.Length == 0)
                return;

            foreach (string line in lines)
                Log.Write("AntiStack diagnostics warning: " + line, LogLevel.WARNING);

            // The mission roster can fill more than one embed when many ratings change together.
            foreach (var group in lines.Chunk(35))
            {
                try
                {
                    var message = await channel.SendMessageAsync(
                        embed: new EmbedBuilder().WithTitle("ANTISTACK WARNING")
                            .WithDescription(string.Join("\n", group)).WithColor(Color.Orange)
                            .WithCurrentTimestamp().Build(),
                        allowedMentions: AllowedMentions.None);
                    NotificationMessageCleanup.TrackForDeletion(channel.Id, message.Id, TimeSpan.FromHours(48));
                }
                catch (Exception exception)
                {
                    Log.Write("Could not send AntiStack warning: " + exception.Message, LogLevel.ERROR);
                }
            }
        }

        private static async Task UpdateMessageAsync(SocketTextChannel channel, ulong botId, DiagnosticMessage post,
            string key, string title, string content, Func<Embed> render)
        {
            try
            {
                if (post.Message == null)
                {
                    post.Message = await FindMessageAsync(channel, botId, key, title);
                    if (post.Message == null)
                    {
                        post.Message = await channel.SendMessageAsync(embed: render(), allowedMentions: AllowedMentions.None);
                        PersistedMessageLookup.Save(key, channel.Id, post.Message.Id);
                        post.LastContent = content;
                    }
                }

                if (post.LastContent != content)
                {
                    await post.Message.ModifyAsync(change => change.Embed = render());
                    post.LastContent = content;
                }
            }
            catch (HttpException exception) when (exception.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                post.Message = null;
                post.LastContent = null;
            }
            catch (Exception exception)
            {
                Log.Write($"Could not update {title}: {exception.Message}", LogLevel.ERROR);
            }
        }

        private static async Task<IUserMessage> FindMessageAsync(SocketTextChannel channel, ulong botId, string key, string title)
        {
            var permissions = channel.Guild.CurrentUser.GetPermissions(channel);
            if (!permissions.ViewChannel || !permissions.ReadMessageHistory)
                throw new InvalidOperationException("The diagnostics channel needs View Channel and Read Message History to reuse the existing message.");

            bool IsDiagnostics(IMessage candidate) =>
                candidate is IUserMessage && candidate.Author.Id == botId && candidate.Embeds.Any(embed => embed.Title == title);

            var saved = await PersistedMessageLookup.TryGetAsync(key, channel);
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
                PersistedMessageLookup.Save(key, channel.Id, retained.Id);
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
                    skill_minute_weight, headcount_modifier, recommendation_queued, sampled_at_utc, player_roster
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
                    reader.GetInt32(11) == 1, new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)),
                    reader.IsDBNull(13) ? null : reader.GetString(13));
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

        private static Embed BuildRosterEmbed(string roster)
        {
            var embed = new EmbedBuilder().WithTitle(RosterTitle);
            if (roster == null)
                return embed.WithDescription("Waiting for a fresh player roster.").Build();

            var players = DiagnosticsWarnings.ParseRoster(roster)?.Players;
            if (players == null || players.Length == 0)
                return embed.WithDescription("No players on either team.").Build();

            var ordered = players.OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(player => player.Skill).ToArray();

            string FormatSection(string heading, IEnumerable<DiagnosticsWarnings.PlayerSkill> team)
            {
                string lines = string.Join("\n", team.Select(player => $"{FormatPlayerName(player.Name)} — **{player.Skill:0.#}**"));
                return $"{heading}\n{(lines.Length > 0 ? lines : "No players.")}";
            }

            string description = FormatSection($"{PlayerList.GetSideEmote(Side.WEST)} **BLUFOR**", ordered.Where(player => player.Side == 1))
                + "\n\n" + FormatSection($"{PlayerList.GetSideEmote(Side.EAST)} **OPFOR**", ordered.Where(player => player.Side == 2));
            var unknown = ordered.Where(player => player.Side != 1 && player.Side != 2).ToArray();
            if (unknown.Length > 0)
                description += "\n\n" + FormatSection("**Team unavailable**", unknown);
            return embed.WithDescription(description).Build();
        }

        internal static string FormatPlayerName(string name)
        {
            string singleLine = Regex.Replace(name ?? "", @"[\p{Cc}\p{Cf}\s]+", " ").Trim();
            if (singleLine.Length == 0)
                return "Unknown player";

            string escaped = Regex.Replace(singleLine, @"[\\`*_~|<>\[\]()]", @"\$0");
            if (escaped.Length <= 44)
                return escaped;
            int length = char.IsHighSurrogate(escaped[42]) ? 42 : 43;
            return escaped.Substring(0, length).TrimEnd('\\') + "…";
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
