An example of a Discord bot showing real-time data of current situation/team balance ingame and the map/terrain/island being played.

- Note that you need to add your own tokens (preferably as environment variable unlike in the current code) and channel IDs to `Program.cs` at least.

## AntiStack diagnostics channel

Run `Team-Balance-Arma/antistack_diagnostics.sql` on the AntiStack database and deploy the matching mission and extension. The extension's database account needs SELECT, INSERT, and UPDATE access to the diagnostics table. The bot account needs SELECT.

The debug posts use the regular team balance channel configured by `guildChannel`. Give the bot View Channel, Read Message History, Send Messages, and Embed Links there. If you have a separate diagnostics channel, keep its ID in `antiStackDiagnosticsChannel` so the bot can remove the old copies and keep using its existing warning history.

The regular team balance message comes first, followed by balance diagnostics and then the roster of in-game player names matched to their skill by Steam GUID. Apply `Team-Balance-Arma/antistack_diagnostics_roster.sql` once after creating the diagnostics table. At startup it reuses its saved message or finds it in channel history, and removes only its own duplicate diagnostics embeds. A sample older than 75 seconds is treated as unavailable.

The bot sends warning DMs for skill changes of at least 5 points between consecutive fresh samples for the same Steam GUID and sustained mismatches in player counts or raw team skill totals. The skill check compares each team's listed player ratings with the raw total reported by the mission. It also warns when a raw team total rises or falls by at least 5 points between consecutive fresh snapshots with the same players on that team. The bot logs each warning and retains its history for 48 hours across restarts. Set `antiStackPostWarnings=true` to also publish the grouped warnings history after the roster.
