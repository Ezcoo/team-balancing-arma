using Discord;
using Discord.Net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace A2WASPDiscordBot_Windows_App
{
    // Tracks bot-sent messages (channel pings or DMs) so they can be deleted a fixed time
    // after being sent, persisted to disk so scheduled deletions survive a bot restart.
    public static class NotificationMessageCleanup
    {
        private static readonly string FilePath = GlobalVariables.dataFolder + "PendingNotificationDeletions.json";
        private static readonly object FileLock = new object();
        private static readonly SemaphoreSlim SweepLock = new SemaphoreSlim(1);

        private class Entry
        {
            public ulong ChannelId { get; set; }
            public ulong MessageId { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
        }

        public static void TrackForDeletion(ulong channelId, ulong messageId, TimeSpan maxAge)
        {
            lock (FileLock)
            {
                var entries = LoadEntries();
                entries.Add(new Entry { ChannelId = channelId, MessageId = messageId, ExpiresAtUtc = DateTime.UtcNow + maxAge });
                SaveEntries(entries);
            }
        }

        public static async Task SweepAsync()
        {
            if (!await SweepLock.WaitAsync(0))
                return;

            try
            {
                List<Entry> due;
                lock (FileLock)
                    due = LoadEntries().FindAll(entry => entry.ExpiresAtUtc <= DateTime.UtcNow);

                var removed = new HashSet<(ulong ChannelId, ulong MessageId)>();
                foreach (var entry in due)
                {
                    try
                    {
                        if (await GlobalVariables.client.Rest.GetChannelAsync(entry.ChannelId) is IMessageChannel channel)
                        {
                            await channel.DeleteMessageAsync(entry.MessageId);
                            removed.Add((entry.ChannelId, entry.MessageId));
                        }
                    }
                    catch (HttpException exception) when (exception.DiscordCode == DiscordErrorCode.UnknownMessage ||
                        exception.DiscordCode == DiscordErrorCode.UnknownChannel)
                    {
                        removed.Add((entry.ChannelId, entry.MessageId));
                    }
                    catch (Exception exception)
                    {
                        Log.Write($"Failed to delete expired notification message {entry.MessageId}: {exception.Message}", LogLevel.ERROR);
                    }
                }

                if (removed.Count > 0)
                {
                    lock (FileLock)
                    {
                        var entries = LoadEntries();
                        entries.RemoveAll(entry => removed.Contains((entry.ChannelId, entry.MessageId)));
                        SaveEntries(entries);
                    }
                }
            }
            finally
            {
                SweepLock.Release();
            }
        }

        private static List<Entry> LoadEntries()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new List<Entry>();
                }

                string json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<List<Entry>>(json) ?? new List<Entry>();
            }
            catch (Exception ex)
            {
                Log.Write("Failed to load pending notification deletions; starting fresh. Error: " + ex, LogLevel.ERROR);
                return new List<Entry>();
            }
        }

        private static void SaveEntries(List<Entry> entries)
        {
            try
            {
                if (!Directory.Exists(GlobalVariables.dataFolder))
                {
                    Directory.CreateDirectory(GlobalVariables.dataFolder);
                }

                File.WriteAllText(FilePath, JsonSerializer.Serialize(entries));
            }
            catch (Exception ex)
            {
                Log.Write("Failed to save pending notification deletions: " + ex, LogLevel.ERROR);
            }
        }
    }
}
