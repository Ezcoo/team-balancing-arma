using Discord;
using Discord.Net;
using Discord.WebSocket;
using MySql.Data.MySqlClient;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Schema;

namespace A2WASPDiscordBot_Windows_App
{
    internal static class AntiStackDiagnostics
    {
        private const string ChannelSetting = "antiStackDiagnosticsChannel";
        private const string WarningPostSetting = "antiStackPostWarnings";
        private const string PersistKey = "antistack_diagnostics";
        private const string Title = "ANTISTACK DIAGNOSTICS";
        private const string RosterKey = "antistack_player_skills";
        private const string RosterTitle = "ANTISTACK PLAYER SKILLS";
        private const string WarningKey = "antistack_warnings";
        private const string WarningTitle = "ANTISTACK WARNINGS";
        private const ulong WarningRecipientId = 106336240990707712UL;
        private static readonly TimeZoneInfo FooterTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "FLE Standard Time" : "Europe/Helsinki");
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
                        await RunAsync(channel, client);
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

        private static async Task RunAsync(SocketTextChannel channel, DiscordSocketClient client)
        {
            ulong botId = client.CurrentUser.Id;
            var balance = new DiagnosticMessage();
            var roster = new DiagnosticMessage();
            bool postWarnings = bool.TryParse(Environment.GetEnvironmentVariable(WarningPostSetting), out bool enabled) && enabled;
            var warningPost = new DiagnosticMessage();
            var warnings = new DiagnosticsWarnings();
            var warningHistory = new DiagnosticsWarningHistory(channel.Id);
            var pendingDirectWarnings = new List<(DateTimeOffset AddedAt, string Text)>();
            DateTimeOffset nextCleanup = DateTimeOffset.UtcNow;
            while (true)
            {
                Sample sample = ReadSample();
                DateTimeOffset now = DateTimeOffset.UtcNow;
                string updateTime = sample == null ? "" : FormatUpdateTime(sample.SampledAt);
                await UpdateMessageAsync(channel, botId, balance, PersistKey, Title,
                    sample == null ? "" : $"{sample.SampledAt:O}", () => BuildEmbed(sample, updateTime));
                await UpdateMessageAsync(channel, botId, roster, RosterKey, RosterTitle,
                    sample?.Roster == null ? "" : $"{sample.Roster}|{updateTime}", () => BuildRosterEmbed(sample?.Roster, updateTime));
                string[] newWarnings = warnings.Observe(sample?.SampledAt, sample?.Roster, now,
                    sample == null ? null : (sample.West.RawSkill, sample.East.RawSkill));
                string warningText = warningHistory.Update(newWarnings, now);
                pendingDirectWarnings.RemoveAll(warning => now - warning.AddedAt >= TimeSpan.FromHours(48));
                pendingDirectWarnings.AddRange(newWarnings.Select(warning => (now, warning)));

                string messageUrl = null;
                if (postWarnings)
                {
                    await UpdateMessageAsync(channel, botId, warningPost, WarningKey, WarningTitle, warningText,
                        () => new EmbedBuilder().WithTitle(WarningTitle).WithDescription(warningText).WithColor(Color.Orange).Build());
                    if (warningPost.Message != null && warningPost.LastContent == warningText)
                        messageUrl = $"https://discord.com/channels/{channel.Guild.Id}/{channel.Id}/{warningPost.Message.Id}";
                }

                if (pendingDirectWarnings.Count > 0 && (!postWarnings || messageUrl != null))
                {
                    await SendWarningDmAsync(client, pendingDirectWarnings.Select(warning => warning.Text).ToArray(), messageUrl, sample?.Roster);
                    pendingDirectWarnings.Clear();
                }
                if (DateTimeOffset.UtcNow >= nextCleanup)
                {
                    await NotificationMessageCleanup.SweepAsync();
                    nextCleanup = DateTimeOffset.UtcNow.AddSeconds(30);
                }
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }

        private static async Task SendWarningDmAsync(DiscordSocketClient client, IReadOnlyList<string> warnings,
            string messageUrl, string roster)
        {
            try
            {
                var user = await client.Rest.GetUserAsync(WarningRecipientId);
                if (user == null)
                {
                    Log.Write("Could not find the AntiStack warning DM recipient.", LogLevel.ERROR);
                    return;
                }

                IMessageChannel dm = await user.CreateDMChannelAsync();
                var warningEmbeds = BuildWarningDms(warnings, messageUrl).ToArray();
                var warningEmbed = warningEmbeds[0];
                var rosterEmbed = new EmbedBuilder().WithTitle(RosterTitle);
                string rosterDescription = FormatRosterDescription(roster);
                if (rosterDescription.Length <= EmbedBuilder.MaxDescriptionLength
                    && warningEmbed.Length + rosterEmbed.Length + rosterDescription.Length <= EmbedBuilder.MaxEmbedLength)
                {
                    rosterEmbed.WithDescription(rosterDescription);
                    await dm.SendMessageAsync(embeds: new[] { warningEmbed, rosterEmbed.Build() }, allowedMentions: AllowedMentions.None);
                }
                else
                {
                    using var attachment = new MemoryStream(Encoding.UTF8.GetBytes($"# {RosterTitle}\n\n{rosterDescription}"));
                    await dm.SendFileAsync(attachment, "antistack-player-roster.md", embed: warningEmbed, allowedMentions: AllowedMentions.None);
                }

                foreach (var additionalEmbed in warningEmbeds.Skip(1))
                    await dm.SendMessageAsync(embed: additionalEmbed, allowedMentions: AllowedMentions.None);
            }
            catch (Exception exception)
            {
                Log.Write("Could not send AntiStack warning DM: " + exception.Message, LogLevel.ERROR);
            }
        }

        private static IEnumerable<Embed> BuildWarningDms(IReadOnlyList<string> warnings, string messageUrl)
        {
            var description = new StringBuilder();
            if (messageUrl != null)
                description.Append($"[Open the diagnostics warnings message]({messageUrl})\n\n");

            foreach (string warning in warnings)
            {
                if (description.Length + warning.Length + 1 > EmbedBuilder.MaxDescriptionLength)
                {
                    yield return BuildEmbed();
                    description.Clear();
                }
                description.Append(warning).Append('\n');
            }

            if (description.Length > 0)
                yield return BuildEmbed();

            Embed BuildEmbed() => new EmbedBuilder().WithTitle("AntiStack warning")
                .WithDescription(description.ToString().TrimEnd()).WithColor(Color.Orange).Build();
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

        private static string FormatUpdateTime(DateTimeOffset sampledAt)
        {
            return TimeZoneInfo.ConvertTime(sampledAt, FooterTimeZone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static Embed BuildEmbed(Sample sample, string updateTime)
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
                .WithDescription($"New joiners should pick {side}.\n")
                .AddField(PlayerList.GetSideEmote(Side.WEST) + " BLUFOR", FormatTeam(sample.West), inline: true)
                .AddField(PlayerList.GetSideEmote(Side.EAST) + " OPFOR", FormatTeam(sample.East), inline: true)
                .AddField("\nActual (=effective) skill formula\n",
                    $"Team raw skill + team skill-minutes gap correction +\nteam player number correction = **Effective skill**")
                .AddField("\nEffective skill skill-minutes gap correction\n",
                    $"{FormatTeamAmountDecimal(sample.Adjustment, "None")} skill\n")
                .AddField("\nSkill-minute tracking\n",
                    $"Cumulative gap: {FormatTeamAmount(sample.Gap, "0")} skill-minutes overhead\n" +
                    $"Rate of change: {FormatGapRate(sample.Gap, sample.West.RawSkill - sample.East.RawSkill)} skill-minutes / min\n\n")
                .AddField("\nEffective skill player number correction\n",
                    $"Current headcount modifier: **{FormatHeadcountCorrectionPercentage(sample.HeadcountModifier)} %**\n" +
                    $"BLUFOR: **{PlayerList.GetSideEmote(Side.WEST) + " +" + Math.Round((GetTeamEffectiveSkillBeforeSkillGapCorrection(sample, sample.West) - sample.West.RawSkill), 1 , MidpointRounding.AwayFromZero)}** skill\n" +
                    $"OPFOR: **{PlayerList.GetSideEmote(Side.EAST) + " +" + Math.Round((GetTeamEffectiveSkillBeforeSkillGapCorrection(sample, sample.East) - sample.East.RawSkill), 1, MidpointRounding.AwayFromZero)}** skill\n")
                .AddField("\nTeam player numbers balancing",
                    $"Current headcount modifier: **{FormatHeadcountCorrectionPercentage(sample.HeadcountModifier)} %**\n" +
                    $"Effective skill based on headcount: **{PlayerList.GetSideEmote(GetLeadingSide(sample)) + " +" + Math.Round((FormatLeadingTeam(sample).RawSkill * (1 + sample.HeadcountModifier)), 1, MidpointRounding.AwayFromZero)}** skill\n")
                .AddField("\nConfiguration parameters\n",
                    $"Skill-minute weight: **{sample.Weight*100:0.} %**\n" +
                    $"Recommendation queued: **{(sample.RecommendationQueued ? "Yes" : "No")}**")
                .WithFooter("Last updated at: " + updateTime)
                .Build();
        }

        private static decimal GetTeamEffectiveSkillBeforeSkillGapCorrection(Sample sample, Team team)
        {
            if (FormatLeadingTeam(sample) == team)
            {
                if (team == sample.West)
                {
                    decimal LeadingTeamEffectiveSkill = sample.West.RawSkill * (1+ FormatHeadcountCorrectionDecimal(sample.HeadcountModifier));
                    LeadingTeamEffectiveSkill = Math.Round(LeadingTeamEffectiveSkill, 1, MidpointRounding.AwayFromZero);
                    return LeadingTeamEffectiveSkill;
                }
                else
                {
                    {
                        decimal LeadingTeamEffectiveSkill = sample.East.RawSkill * (1 + FormatHeadcountCorrectionDecimal(sample.HeadcountModifier));
                        LeadingTeamEffectiveSkill = Math.Round(LeadingTeamEffectiveSkill, 1, MidpointRounding.AwayFromZero);
                        return LeadingTeamEffectiveSkill;
                    }
                }
            }
            else
            {
                if (team == sample.West)
                {
                    decimal LosingTeamEffectiveSkill = sample.West.RawSkill;
                    LosingTeamEffectiveSkill = Math.Round(LosingTeamEffectiveSkill, 1, MidpointRounding.AwayFromZero);
                    return LosingTeamEffectiveSkill;
                }
                else
                {
                    decimal LosingTeamEffectiveSkill = sample.East.RawSkill;
                    LosingTeamEffectiveSkill = Math.Round(LosingTeamEffectiveSkill, 1, MidpointRounding.AwayFromZero);
                    return LosingTeamEffectiveSkill;
                }
            }
        }

        private static Team FormatLeadingTeam(Sample sample)
        {
            Side team = (sample.West.EffectiveSkill - sample.East.EffectiveSkill) > 0 ? (Side.WEST) : (Side.EAST);

            if (team == Side.WEST)
            {
                return sample.West;
            }

            return sample.East;
        }

        private static Side GetLeadingSide(Sample sample)
        {
            Side team = (sample.West.EffectiveSkill - sample.East.EffectiveSkill) > 0 ? (Side.WEST) : (Side.EAST);

            return team;
        }

        private static int FormatHeadcountCorrectionPercentage(decimal headcountModifier)
        {
            int totalPlayers = (PlayerList.GetPlayerCountOnSide(Side.WEST) + PlayerList.GetPlayerCountOnSide(Side.EAST));

            if (totalPlayers < 12)
            {
                if (totalPlayers < 8)
                {
                    return 30;
                }

                return 15;
            } else 
            {
                return 0;
            }
        }

        private static decimal FormatHeadcountCorrectionDecimal(decimal headcountModifier)
        {
            int totalPlayers = (PlayerList.GetPlayerCountOnSide(Side.WEST) + PlayerList.GetPlayerCountOnSide(Side.EAST));

            if (totalPlayers < 12)
            {
                if (totalPlayers < 8)
                {
                    return 0.3M;
                }

                return 0.15M;
            }
            else
            {
                return 0;
            }
        }

        private static Embed BuildRosterEmbed(string roster, string updateTime)
        {
            var embed = new EmbedBuilder().WithTitle(RosterTitle).WithDescription(FormatRosterDescription(roster));
            if (roster != null)
                embed.WithFooter("Last updated at: " + updateTime);
            return embed.Build();
        }

        private static string FormatRosterDescription(string roster)
        {
            if (roster == null)
                return "Waiting for a fresh player roster.";

            DiagnosticsWarnings.PlayerSkill[] players;
            try
            {
                players = DiagnosticsWarnings.ParseRoster(roster)?.Players;
            }
            catch (System.Text.Json.JsonException)
            {
                return "Player roster unavailable.";
            }
            if (players == null || players.Length == 0)
                return "No players on either team.";

            var ordered = players.OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(player => player.Skill).ToArray();

            string FormatSection(string heading, IEnumerable<DiagnosticsWarnings.PlayerSkill> team)
            {
                string lines = string.Join("\n", team.Select(player => $"{FormatPlayerName(player.Name)} — **{player.Skill:0}**"));
                return $"{heading}\n{(lines.Length > 0 ? lines : "No players.")}";
            }

            string description = FormatSection($"{PlayerList.GetSideEmote(Side.WEST)} **BLUFOR**", ordered.Where(player => player.Side == 1))
                + "\n\n" + FormatSection($"{PlayerList.GetSideEmote(Side.EAST)} **OPFOR**", ordered.Where(player => player.Side == 2));
            var unknown = ordered.Where(player => player.Side != 1 && player.Side != 2).ToArray();
            if (unknown.Length > 0)
                description += "\n\n" + FormatSection("**Team unavailable**", unknown);
            return description;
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

        private static string FormatGapRate(decimal gap, decimal westMinusEastRate)
        {
            if (gap == 0)
                return FormatTeamAmount(westMinusEastRate, "0");

            Side leader = gap > 0 ? Side.WEST : Side.EAST;
            decimal leaderRate = leader == Side.WEST ? westMinusEastRate : -westMinusEastRate;
            return $"{PlayerList.GetSideEmote(leader)} **{leaderRate:+0;-0;0}**";
        }

        private static string FormatTeamAmount(decimal amount, string zeroLabel, string numberFormat = "0.")
        {
            if (amount == 0)
                return $"**{zeroLabel}**";

            var (teamSide, teamName) = amount > 0 ? (Side.WEST, "") : (Side.EAST, "");
            return $"{PlayerList.GetSideEmote(teamSide)} ** {Math.Abs(amount).ToString(numberFormat)}**";
        }

        private static string FormatTeamAmountDecimal(decimal amount, string zeroLabel)
        {
            if (amount == 0)
                return $"**{zeroLabel}**";

            var (teamSide, teamName) = amount > 0 ? (Side.WEST, "") : (Side.EAST, "");
            return $"{PlayerList.GetSideEmote(teamSide)} **+{Math.Abs(amount):0.#}**";
        }

        private static string FormatTeamAmountPercentage(decimal amount, string zeroLabel)
        {
            if (amount == 0)
                return $"**{zeroLabel}**";

            var (teamSide, teamName) = amount > 0 ? (Side.WEST, "") : (Side.EAST, "");
            return $"{PlayerList.GetSideEmote(teamSide)} **+{Math.Abs(amount*100):0.#} %**";
        }

        private static string FormatTeam(Team team) =>
            $"Players: **{team.Players}**\nRaw skill: **{team.RawSkill:0.#}**\nEffective skill: **{team.EffectiveSkill:0.#}**";
    }
}
