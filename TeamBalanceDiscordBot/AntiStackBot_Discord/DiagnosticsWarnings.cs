using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace A2WASPDiscordBot_Windows_App
{
    internal sealed class DiagnosticsWarnings
    {
        private const decimal SkillJump = 5m;
        // The mission can take two minutes to reconcile the active database roster.
        private static readonly TimeSpan MismatchGrace = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(15);
        private const int FlushGraceSeconds = 10;
        private static readonly TimeSpan RepeatCooldown = TimeSpan.FromMinutes(1);

        internal sealed record PlayerSkill(string Guid, string Name, decimal Skill, int Side = 0);
        internal sealed record PlayerActivity(string Kind, string Name, int Side, long UnixSeconds);
        internal sealed record Roster(PlayerSkill[] Players, string[] IngameIds, int? TrackedCount,
            long LastFlushUnixSeconds = 0, PlayerActivity[] Activity = null, decimal? SignedSupplyCompensationPercent = null);

        private DateTimeOffset? previousSample;
        private long lastSeenFlush;
        private readonly Dictionary<string, DateTimeOffset> recentlyReported = new();
        private readonly Dictionary<string, decimal> previousSkills = new();
        private readonly Dictionary<int, (string Roster, decimal RawTotal, decimal ListedTotal, bool TotalsMatch)> previousTeamSkills = new();
        private readonly Dictionary<int, (decimal From, int Direction)> pendingTeamSkillJumps = new();
        private sealed record SkillMismatch(string Roster, DateTimeOffset Since, bool Reported);
        private readonly Dictionary<int, SkillMismatch> skillMismatches = new();
        private (string Roster, int Tracked)? mismatch;
        private DateTimeOffset mismatchSince;
        private bool mismatchReported;

        internal static Roster ParseRoster(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return null;
            return payload.TrimStart().StartsWith("[", StringComparison.Ordinal)
                ? new Roster(JsonSerializer.Deserialize<PlayerSkill[]>(payload), null, null)
                : JsonSerializer.Deserialize<Roster>(payload);
        }

        internal string[] Observe(DateTimeOffset? sampledAt, string payload, DateTimeOffset now,
            (decimal West, decimal East)? rawTotals)
        {
            if (!sampledAt.HasValue || payload == null || now - sampledAt.Value > MaxSampleGap)
            {
                Reset();
                return Array.Empty<string>();
            }
            if (previousSample == sampledAt)
                return Array.Empty<string>();
            if (previousSample.HasValue &&
                (sampledAt.Value < previousSample.Value || sampledAt.Value - previousSample.Value > MaxSampleGap))
                Reset();

            Roster roster;
            try
            {
                roster = ParseRoster(payload);
            }
            catch (JsonException exception)
            {
                Reset();
                Log.Write("Could not read AntiStack warning data: " + exception.Message, LogLevel.ERROR);
                return Array.Empty<string>();
            }
            if (roster?.Players == null)
            {
                Reset();
                return Array.Empty<string>();
            }

            if (roster.LastFlushUnixSeconds != lastSeenFlush)
            {
                Reset();
                lastSeenFlush = roster.LastFlushUnixSeconds;
            }
            if (lastSeenFlush > 0 && sampledAt.Value.ToUnixTimeSeconds() - lastSeenFlush < FlushGraceSeconds)
                return Array.Empty<string>();

            foreach (string key in recentlyReported.Where(entry => now - entry.Value >= RepeatCooldown).Select(entry => entry.Key).ToArray())
                recentlyReported.Remove(key);

            var warnings = new List<string>();
            var sidesWithPlayerJumps = new HashSet<int>();
            var seen = new HashSet<string>();
            foreach (var player in roster.Players)
            {
                if (string.IsNullOrEmpty(player.Guid) || !seen.Add(player.Guid))
                    continue;

                if (previousSkills.TryGetValue(player.Guid, out decimal oldSkill) &&
                    Math.Abs(player.Skill - oldSkill) >= SkillJump)
                {
                    sidesWithPlayerJumps.Add(player.Side);
                    string team = player.Side switch
                    {
                        1 => $" ({PlayerList.GetSideEmote(Side.WEST)} BLUFOR)",
                        2 => $" ({PlayerList.GetSideEmote(Side.EAST)} OPFOR)",
                        _ => ""
                    };
                    AddWarning($"player:{player.Guid}", $"**{AntiStackDiagnostics.FormatPlayerName(player.Name)}**{team}: skill changed from **{oldSkill:0.#}** to **{player.Skill:0.#}** (**{player.Skill - oldSkill:+0.#;-0.#;0}**).", now, warnings);
                }
                previousSkills[player.Guid] = player.Skill;
            }
            foreach (string absent in previousSkills.Keys.Where(guid => !seen.Contains(guid)).ToArray())
                previousSkills.Remove(absent);

            previousSample = sampledAt;
            bool hasTeamSkills = rawTotals.HasValue && roster.IngameIds != null &&
                roster.Players.All(player => (player.Side == 1 || player.Side == 2) && !string.IsNullOrEmpty(player.Guid));
            bool hasConsistentRoster = hasTeamSkills && roster.TrackedCount == seen.Count && seen.SetEquals(roster.IngameIds);
            if (!hasConsistentRoster)
            {
                previousTeamSkills.Clear();
                pendingTeamSkillJumps.Clear();
            }

            if (hasTeamSkills)
            {
                CheckSkillTotal(roster.Players, 1, rawTotals.Value.West, sampledAt.Value, now, hasConsistentRoster, sidesWithPlayerJumps, warnings);
                CheckSkillTotal(roster.Players, 2, rawTotals.Value.East, sampledAt.Value, now, hasConsistentRoster, sidesWithPlayerJumps, warnings);
            }
            else
            {
                skillMismatches.Clear();
            }
            if (roster.IngameIds == null || !roster.TrackedCount.HasValue)
            {
                mismatch = null;
                mismatchReported = false;
                return warnings.ToArray();
            }

            string[] ids = roster.IngameIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            int tracked = roster.TrackedCount.Value;
            if (ids.Length == tracked)
            {
                mismatch = null;
                mismatchReported = false;
                return warnings.ToArray();
            }

            var current = (string.Join(",", ids), tracked);
            if (mismatch != current)
            {
                mismatch = current;
                mismatchSince = sampledAt.Value;
            }
            if (!mismatchReported && sampledAt.Value - mismatchSince >= MismatchGrace)
            {
                AddWarning("player-count", $"Player-count mismatch for at least {MismatchGrace.TotalSeconds:0} seconds with a stable roster: {ids.Length} in game, {tracked} tracked by AntiStack.", now, warnings);
                mismatchReported = true;
            }
            return warnings.ToArray();
        }

        private void CheckSkillTotal(PlayerSkill[] players, int side, decimal rawTotal, DateTimeOffset sampledAt,
            DateTimeOffset now, bool hasConsistentRoster, HashSet<int> sidesWithPlayerJumps, List<string> warnings)
        {
            var team = players.Where(player => player.Side == side).DistinctBy(player => player.Guid).ToArray();
            string roster = string.Join(",", team.Select(player => player.Guid).OrderBy(guid => guid, StringComparer.Ordinal));
            var (teamSide, name) = side == 1 ? (Side.WEST, "BLUFOR") : (Side.EAST, "OPFOR");

            // Allow up to one point of difference for whole-number snapshots.
            decimal roundingTolerance = rawTotal == decimal.Truncate(rawTotal) ? 1m : 0m;
            decimal listedTotal = Math.Round(team.Sum(player => player.Skill), 1);
            bool totalsMismatch = Math.Abs(listedTotal - Math.Round(rawTotal, 1)) > roundingTolerance;
            skillMismatches.TryGetValue(side, out SkillMismatch mismatch);
            bool alreadyReported = totalsMismatch && (mismatch?.Reported ?? false);

            if (hasConsistentRoster)
            {
                // Raw totals and the roster can reflect a disconnect on different samples.
                bool hadPendingJump = pendingTeamSkillJumps.Remove(side, out var pending);
                if (previousTeamSkills.TryGetValue(side, out var previous) && previous.Roster == roster && !alreadyReported)
                {
                    decimal change = rawTotal - previous.RawTotal;
                    bool explainedByPlayer = sidesWithPlayerJumps.Contains(side) &&
                        Math.Abs(change - (listedTotal - previous.ListedTotal)) <= roundingTolerance;
                    decimal confirmedChange = rawTotal - pending.From;
                    if (hadPendingJump && confirmedChange * pending.Direction >= SkillJump && !explainedByPlayer)
                    {
                        string key = totalsMismatch ? $"skill-mismatch:{side}" : $"team-jump:{side}";
                        AddWarning(key, $"{PlayerList.GetSideEmote(teamSide)} **{name} raw team skill changed** from **{pending.From:0.#}** to **{rawTotal:0.#}** (**{confirmedChange:+0.#;-0.#;0}**) with the same players.", now, warnings);
                        alreadyReported = totalsMismatch;
                    }
                    else if (!hadPendingJump && previous.TotalsMatch && Math.Abs(change) >= SkillJump && !explainedByPlayer)
                    {
                        pendingTeamSkillJumps[side] = (previous.RawTotal, Math.Sign(change));
                    }
                }
                previousTeamSkills[side] = (roster, rawTotal, listedTotal, !totalsMismatch);
            }

            if (!totalsMismatch)
            {
                skillMismatches.Remove(side);
                return;
            }

            DateTimeOffset mismatchStarted = mismatch?.Roster == roster ? mismatch.Since : sampledAt;
            if (alreadyReported || sampledAt - mismatchStarted < MismatchGrace)
            {
                skillMismatches[side] = new SkillMismatch(roster, mismatchStarted, alreadyReported);
                return;
            }

            AddWarning($"skill-mismatch:{side}", $"{PlayerList.GetSideEmote(teamSide)} **{name} raw skill mismatch**: listed players total **{listedTotal:0.#}**, in-game raw total **{rawTotal:0.#}**.", now, warnings);
            skillMismatches[side] = new SkillMismatch(roster, mismatchStarted, true);
        }

        private void AddWarning(string issue, string text, DateTimeOffset now, List<string> warnings)
        {
            if (recentlyReported.TryAdd(issue, now))
                warnings.Add(text);
        }

        private void Reset()
        {
            previousSample = null;
            previousSkills.Clear();
            previousTeamSkills.Clear();
            pendingTeamSkillJumps.Clear();
            skillMismatches.Clear();
            mismatch = null;
            mismatchReported = false;
        }
    }
}
