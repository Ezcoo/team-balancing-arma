using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace A2WASPDiscordBot_Windows_App
{
    internal sealed class DiagnosticsWarningHistory
    {
        private const int WarningTextLimit = 4000;
        private static readonly TimeSpan Retention = TimeSpan.FromHours(48);

        private sealed record Entry(DateTimeOffset RecordedAt, string Text);
        private readonly string path;
        private readonly List<Entry> entries;
        private bool dirty;

        public DiagnosticsWarningHistory(ulong channelId)
            : this(Path.Combine(GlobalVariables.dataFolder, $"AntiStackWarnings_{channelId}.json"))
        {
        }

        internal DiagnosticsWarningHistory(string path)
        {
            this.path = path;
            try
            {
                if (File.Exists(path))
                    entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path));
            }
            catch (Exception exception)
            {
                Log.Write("Could not read AntiStack warning history: " + exception.Message, LogLevel.ERROR);
            }
            entries ??= new List<Entry>();
        }

        public string Update(string[] newWarnings, DateTimeOffset now)
        {
            if (entries.RemoveAll(entry => now - entry.RecordedAt >= Retention) > 0)
                dirty = true;

            foreach (string warning in newWarnings)
            {
                Log.Write("AntiStack diagnostics warning: " + warning, LogLevel.WARNING);
                entries.Add(new Entry(now, warning));
                dirty = true;
            }

            if (dirty)
                Save();
            if (entries.Count == 0)
                return "No warnings in the last 48 hours.";

            var description = new StringBuilder();
            int shown = 0;
            foreach (Entry entry in entries.AsEnumerable().Reverse())
            {
                string line = $"<t:{entry.RecordedAt.ToUnixTimeSeconds()}:R> · {entry.Text}";
                if (description.Length + line.Length + 1 > WarningTextLimit)
                    break;
                description.AppendLine(line);
                shown++;
            }
            if (shown < entries.Count)
                description.Append($"\n{entries.Count - shown} older warnings are outside the message limit.");
            return description.ToString().TrimEnd();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temporaryPath = path + ".tmp";
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(entries));
                File.Move(temporaryPath, path, overwrite: true);
                dirty = false;
            }
            catch (Exception exception)
            {
                Log.Write("Could not save AntiStack warning history: " + exception.Message, LogLevel.ERROR);
            }
        }
    }
}
