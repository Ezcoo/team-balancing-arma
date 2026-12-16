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
        private const string PreviousChannelSetting = "antiStackDiagnosticsChannel";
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
        private static ulong statusMessageId;

        private sealed record Team(int Players, decimal RawSkill, decimal EffectiveSkill);
        private sealed record Sample(int Side, Team West, Team East, decimal Gap, decimal Adjustment,
            decimal Weight, decimal HeadcountModifier, bool RecommendationQueued, DateTimeOffset SampledAt, string Roster);

        private sealed class DiagnosticMessage
        {
            public IUserMessage Message { get; set; }
            public string LastContent { get; set; }
        }

        public static void Start(DiscordSocketClient client, SocketTextChannel channel, ulong statusId)
        {
            Volatile.Write(ref statusMessageId, statusId);
            if (Interlocked.Exchange(ref running, 1) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(channel, client);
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
            ulong.TryParse(Environment.GetEnvironmentVariable(PreviousChannelSetting), out ulong previousChannelId);
            var warningHistory = new DiagnosticsWarningHistory(previousChannelId == 0 ? channel.Id : previousChannelId);
            var previousChannel = previousChannelId != 0 && previousChannelId != channel.Id
                ? client.GetChannel(previousChannelId) as SocketTextChannel : null;
            var pendingDirectWarnings = new List<(DateTimeOffset AddedAt, string Text)>();
            var skillSamples = new Queue<(DateTimeOffset SampledAt, decimal West, decimal East)>();
            DateTimeOffset nextCleanup = DateTimeOffset.UtcNow;
            while (true)
            {
                Sample sample = ReadSample();
                var skillRates = GetTeamSkillRates(sample, skillSamples);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                string updateTime = sample == null ? "" : FormatUpdateTime(sample.SampledAt);
                await UpdateMessageAsync(channel, botId, Volatile.Read(ref statusMessageId), balance, PersistKey, Title,
                    sample == null ? "" : $"{sample.SampledAt:O}", () => BuildEmbed(sample, updateTime, skillRates));
                if (balance.Message != null)
                {
                    await UpdateMessageAsync(channel, botId, balance.Message.Id, roster, RosterKey, RosterTitle,
                        sample?.Roster == null ? "" : $"{sample.Roster}|{updateTime}", () => BuildRosterEmbed(sample?.Roster, updateTime));
                }
                string[] newWarnings = warnings.Observe(sample?.SampledAt, sample?.Roster, now,
                    sample == null ? null : (sample.West.RawSkill, sample.East.RawSkill));
                string warningText = warningHistory.Update(newWarnings, now);
                pendingDirectWarnings.RemoveAll(warning => now - warning.AddedAt >= TimeSpan.FromHours(48));
                pendingDirectWarnings.AddRange(newWarnings.Select(warning => (now, warning)));

                string messageUrl = null;
                if (postWarnings && balance.Message != null && roster.Message != null)
                {
                    await UpdateMessageAsync(channel, botId, roster.Message.Id, warningPost, WarningKey, WarningTitle, warningText,
                        () => new EmbedBuilder().WithTitle(WarningTitle).WithDescription(warningText).WithColor(Color.Orange).Build());
                    if (warningPost.Message != null && warningPost.LastContent == warningText)
                        messageUrl = $"https://discord.com/channels/{channel.Guild.Id}/{channel.Id}/{warningPost.Message.Id}";
                }

                if (pendingDirectWarnings.Count > 0 && (!postWarnings || messageUrl != null))
                {
                    await SendWarningDmAsync(client, pendingDirectWarnings.Select(warning => warning.Text).ToArray(), messageUrl, sample?.Roster);
                    pendingDirectWarnings.Clear();
                }
                if (previousChannel != null && balance.Message != null && roster.Message != null
                    && (!postWarnings || warningPost.Message != null))
                {
                    try
                    {
                        // All matching posts in the previous channel are older than this cutoff.
                        await FindMessageAsync(previousChannel, botId, ulong.MaxValue, PersistKey, Title);
                        await FindMessageAsync(previousChannel, botId, ulong.MaxValue, RosterKey, RosterTitle);
                        if (postWarnings)
                            await FindMessageAsync(previousChannel, botId, ulong.MaxValue, WarningKey, WarningTitle);
                    }
                    catch (Exception exception)
                    {
                        Log.Write("Could not remove the previous diagnostics posts: " + exception.Message, LogLevel.ERROR);
                    }
                    previousChannel = null;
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

        private static async Task UpdateMessageAsync(SocketTextChannel channel, ulong botId, ulong afterMessageId, DiagnosticMessage post,
            string key, string title, string content, Func<Embed> render)
        {
            try
            {
                if (post.Message == null || post.Message.Id <= afterMessageId)
                {
                    post.Message = null;
                    post.LastContent = null;
                    post.Message = await FindMessageAsync(channel, botId, afterMessageId, key, title);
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

        private static async Task<IUserMessage> FindMessageAsync(SocketTextChannel channel, ulong botId, ulong afterMessageId, string key, string title)
        {
            var permissions = channel.Guild.CurrentUser.GetPermissions(channel);
            if (!permissions.ViewChannel || !permissions.ReadMessageHistory)
                throw new InvalidOperationException("The diagnostics channel needs View Channel and Read Message History to reuse the existing message.");

            bool IsDiagnostics(IMessage candidate) =>
                candidate is IUserMessage && candidate.Author.Id == botId && candidate.Embeds.Any(embed => embed.Title == title);

            var saved = await PersistedMessageLookup.TryGetAsync(key, channel);
            IUserMessage retained = IsDiagnostics(saved) && saved.Id > afterMessageId ? saved : null;

            // Read the channel before posting. The saved ID is a fast recovery path even if history is incomplete.
            await foreach (var page in ((IMessageChannel)channel).GetMessagesAsync(limit: int.MaxValue))
            {
                foreach (var candidate in page.OrderByDescending(item => item.Id))
                {
                    if (!IsDiagnostics(candidate))
                        continue;
                    var existing = (IUserMessage)candidate;
                    if (existing.Id > afterMessageId && retained == null)
                    {
                        retained = existing;
                    }
                    else if (existing.Id != retained?.Id)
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

        private static (decimal West, decimal East)? GetTeamSkillRates(Sample sample,
            Queue<(DateTimeOffset SampledAt, decimal West, decimal East)> skillSamples)
        {
            if (sample == null)
            {
                skillSamples.Clear();
                return null;
            }

            if (skillSamples.Count > 0)
            {
                DateTimeOffset latest = skillSamples.Last().SampledAt;
                if (sample.SampledAt < latest || sample.SampledAt - latest > TimeSpan.FromMinutes(1))
                    skillSamples.Clear();
            }
            if (skillSamples.Count == 0 || skillSamples.Last().SampledAt < sample.SampledAt)
                skillSamples.Enqueue((sample.SampledAt, sample.West.RawSkill, sample.East.RawSkill));

            while (sample.SampledAt - skillSamples.Peek().SampledAt > TimeSpan.FromMinutes(1))
                skillSamples.Dequeue();

            var baseline = skillSamples.Peek();
            decimal elapsedSeconds = (decimal)(sample.SampledAt - baseline.SampledAt).TotalSeconds;
            if (elapsedSeconds == 0)
                return null;

            return ((sample.West.RawSkill - baseline.West) * 60 / elapsedSeconds,
                (sample.East.RawSkill - baseline.East) * 60 / elapsedSeconds);
        }

        private static Embed BuildEmbed(Sample sample, string updateTime, (decimal West, decimal East)? skillRates)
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
            int totalPlayers = sample.West.Players + sample.East.Players;
            decimal headcountRate = totalPlayers < 8 ? sample.HeadcountModifier * 2
                : totalPlayers < 12 ? sample.HeadcountModifier : 0;
            int playerDifference = sample.West.Players - sample.East.Players;
            string headcountCorrection = PlayerList.GetSideEmote(Side.WEST) + "" + PlayerList.GetSideEmote(Side.EAST) + " Teams have equal number of players.";
            if (playerDifference != 0)
            {
                Side largerSide = playerDifference > 0 ? Side.WEST : Side.EAST;
                Team largerTeam = playerDifference > 0 ? sample.West : sample.East;
                decimal bonus = Math.Abs(playerDifference) * headcountRate;
                headcountCorrection = $"{PlayerList.GetSideEmote(largerSide)} {FormatHeadcountCorrection(largerTeam, bonus)}";
            }

            return embed
                .WithDescription($"New joiners should pick {side}.\n")
                .AddField(PlayerList.GetSideEmote(Side.WEST) + " BLUFOR", FormatTeam(sample.West), inline: true)
                .AddField(PlayerList.GetSideEmote(Side.EAST) + " OPFOR", FormatTeam(sample.East), inline: true)
                .AddField("\nActual (=effective) skill formula\n",
                    "_Team raw skill_ \n× _Headcount multiplier_ \n+ _Skill-minutes gap total correction_ \n= __Effective skill__")
                .AddField("\nHeadcount balancing\n",
                    $"Team skill multiplier per extra player: **{headcountRate:0.#%}**\n" +
                    headcountCorrection)
                .AddField("\nSkill-minutes gap total correction\n",
                    $"{FormatTeamAmountDecimal(sample.Adjustment, "None")} skill\n")
                .AddField("\nSkill-minutes gap tracking\n",
                    $"Rate of change: {FormatGapRate(sample.Gap, sample.West.RawSkill - sample.East.RawSkill)} skill-minutes / min\n" +
                    $"Total gap: {FormatTeamAmount(sample.Gap, "0")} skill-minutes overhead\n" +
                    $"Rate of team skill change: {FormatLeadingTeamSkillRate(sample.Gap, skillRates)}")
                .AddField("\nConfiguration parameters\n",
                    $"Skill-minute weight: **{sample.Weight*100:0.} %**\n" +
                    $"Recommendation queued: **{(sample.RecommendationQueued ? "Yes" : "No")}**")
                .WithFooter("Last updated at: " + updateTime)
                .Build();
        }

        private static string FormatLeadingTeamSkillRate(decimal gap, (decimal West, decimal East)? rates)
        {
            if (gap == 0)
                return "Cumulative gap is tied.";
            if (!rates.HasValue)
                return "Waiting for another sample.";

            Side leader = gap > 0 ? Side.WEST : Side.EAST;
            decimal leaderRate = leader == Side.WEST ? rates.Value.West : rates.Value.East;
            string rate = leaderRate.ToString("+0.#;-0.#;+0", CultureInfo.GetCultureInfo("fi-FI"));
            return $"{PlayerList.GetSideEmote(leader)} **{rate}** skill / min";
        }

        private static string FormatHeadcountCorrection(Team team, decimal bonus) =>
            $"**{team.RawSkill * bonus:+0.#;-0.#;+0}** skill";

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
