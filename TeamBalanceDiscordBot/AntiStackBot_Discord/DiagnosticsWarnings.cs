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
        private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(10);

        internal sealed record PlayerSkill(string Guid, string Name, decimal Skill, int Side = 0);
        internal sealed record Roster(PlayerSkill[] Players, string[] IngameIds, int? TrackedCount);

        private DateTimeOffset? previousSample;
        private readonly Dictionary<string, decimal> previousSkills = new();
        private readonly Dictionary<int, (string Roster, decimal RawTotal)> previousTeamSkills = new();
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

            var warnings = new List<string>();
            var seen = new HashSet<string>();
            foreach (var player in roster.Players)
            {
                if (string.IsNullOrEmpty(player.Guid) || !seen.Add(player.Guid))
                    continue;

                if (previousSkills.TryGetValue(player.Guid, out decimal oldSkill) &&
                    Math.Abs(player.Skill - oldSkill) >= SkillJump)
                {
                    string team = player.Side switch
                    {
                        1 => $" ({PlayerList.GetSideEmote(Side.WEST)} BLUFOR)",
                        2 => $" ({PlayerList.GetSideEmote(Side.EAST)} OPFOR)",
                        _ => ""
                    };
                    warnings.Add($"**{AntiStackDiagnostics.FormatPlayerName(player.Name)}**{team}: skill changed from **{oldSkill:0.#}** to **{player.Skill:0.#}** (**{player.Skill - oldSkill:+0.#;-0.#;0}**).");
                }
                previousSkills[player.Guid] = player.Skill;
            }
            foreach (string absent in previousSkills.Keys.Where(guid => !seen.Contains(guid)).ToArray())
                previousSkills.Remove(absent);

            previousSample = sampledAt;
            bool hasTeamSkills = rawTotals.HasValue && roster.IngameIds != null &&
                roster.Players.All(player => (player.Side == 1 || player.Side == 2) && !string.IsNullOrEmpty(player.Guid));
            bool hasCompleteRoster = hasTeamSkills && seen.SetEquals(roster.IngameIds);
            if (!hasCompleteRoster)
                previousTeamSkills.Clear();

            if (hasTeamSkills)
            {
                CheckSkillTotal(roster.Players, 1, rawTotals.Value.West, sampledAt.Value, hasCompleteRoster, warnings);
                CheckSkillTotal(roster.Players, 2, rawTotals.Value.East, sampledAt.Value, hasCompleteRoster, warnings);
            }
            else
            {
                skillMismatches.Clear();
            }
            if (roster.IngameIds == null || !roster.TrackedCount.HasValue)
            {
                mismatch = null;
                return warnings.ToArray();
            }

            string[] ids = roster.IngameIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            int tracked = roster.TrackedCount.Value;
            if (ids.Length == tracked)
            {
                mismatch = null;
                return warnings.ToArray();
            }

            var current = (string.Join(",", ids), tracked);
            if (mismatch != current)
            {
                mismatch = current;
                mismatchSince = sampledAt.Value;
                mismatchReported = false;
            }
            if (!mismatchReported && sampledAt.Value - mismatchSince >= MismatchGrace)
            {
                warnings.Add($"Player-count mismatch for at least {MismatchGrace.TotalSeconds:0} seconds with a stable roster: {ids.Length} in game, {tracked} tracked by AntiStack.");
                mismatchReported = true;
            }
            return warnings.ToArray();
        }

        private void CheckSkillTotal(PlayerSkill[] players, int side, decimal rawTotal, DateTimeOffset sampledAt,
            bool hasCompleteRoster, List<string> warnings)
        {
            var team = players.Where(player => player.Side == side).DistinctBy(player => player.Guid).ToArray();
            string roster = string.Join(",", team.Select(player => player.Guid).OrderBy(guid => guid, StringComparer.Ordinal));
            var (teamSide, name) = side == 1 ? (Side.WEST, "BLUFOR") : (Side.EAST, "OPFOR");

            if (hasCompleteRoster)
            {
                if (previousTeamSkills.TryGetValue(side, out var previous) && previous.Roster == roster &&
                    Math.Abs(rawTotal - previous.RawTotal) >= SkillJump)
                {
                    decimal change = rawTotal - previous.RawTotal;
                    warnings.Add($"{PlayerList.GetSideEmote(teamSide)} **{name} raw team skill changed** from **{previous.RawTotal:0.#}** to **{rawTotal:0.#}** (**{change:+0.#;-0.#;0}**) with the same players.");
                }
                previousTeamSkills[side] = (roster, rawTotal);
            }

            // Allow up to one point of difference for whole-number snapshots.
            decimal roundingTolerance = rawTotal == decimal.Truncate(rawTotal) ? 1m : 0m;
            decimal listedTotal = Math.Round(team.Sum(player => player.Skill), 1);
            rawTotal = Math.Round(rawTotal, 1);
            if (Math.Abs(listedTotal - rawTotal) <= roundingTolerance)
            {
                skillMismatches.Remove(side);
                return;
            }

            if (!skillMismatches.TryGetValue(side, out SkillMismatch mismatch) || mismatch.Roster != roster)
            {
                mismatch = new SkillMismatch(roster, sampledAt, false);
                skillMismatches[side] = mismatch;
            }
            if (mismatch.Reported || sampledAt - mismatch.Since < MismatchGrace)
                return;

            warnings.Add($"{PlayerList.GetSideEmote(teamSide)} **{name} raw skill mismatch**: listed players total **{listedTotal:0.#}**, in-game raw total **{rawTotal:0.#}**.");
            skillMismatches[side] = mismatch with { Reported = true };
        }

        private void Reset()
        {
            previousSample = null;
            previousSkills.Clear();
            previousTeamSkills.Clear();
            skillMismatches.Clear();
            mismatch = null;
        }
    }
}
