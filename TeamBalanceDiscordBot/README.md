An example of a Discord bot showing real-time data of current situation/team balance ingame and the map/terrain/island being played.

- Note that you need to add your own tokens (preferably as environment variable unlike in the current code) and channel IDs to `Program.cs` at least.

## AntiStack diagnostics channel

Run `Team-Balance-Arma/antistack_diagnostics.sql` on the AntiStack database and deploy the matching mission and extension. The extension's database account needs SELECT, INSERT, and UPDATE access to the diagnostics table. The bot account needs SELECT.

Set `antiStackDiagnosticsChannel` to the numeric ID of a dedicated Discord text channel. Give the bot View Channel, Read Message History, Send Messages, and Embed Links there. Leave the variable unset to disable the embed.

The bot updates three messages in place in the diagnostics channel. The second shows current in-game player names matched to their skill by Steam GUID. Apply `Team-Balance-Arma/antistack_diagnostics_roster.sql` once after creating the diagnostics table. At startup it reuses its saved message or finds it in channel history, and removes only its own duplicate diagnostics embeds. A sample older than 75 seconds is treated as unavailable.

The warnings message groups skill changes of at least 5 points between consecutive fresh samples for the same Steam GUID and sustained mismatches in player counts or raw team skill totals. The skill check compares each team's listed player ratings with the raw total reported by the mission. It also warns when a raw team total rises or falls by at least 5 points between consecutive fresh snapshots with the same players on that team. The bot logs each warning, retains it for 48 hours across restarts, and removes expired warnings from the message.
