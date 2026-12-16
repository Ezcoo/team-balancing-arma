using Discord;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace A2WASPDiscordBot_Windows_App
{
    internal static class DiscordMessageEdits
    {
        private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(5);
        private static readonly SemaphoreSlim EditLock = new SemaphoreSlim(1);
        private static readonly Stopwatch TimeSinceLastEdit = new Stopwatch();

        public static async Task UpdateEmbedAsync(IUserMessage message, Embed embed)
        {
            await EditLock.WaitAsync();
            try
            {
                if (TimeSinceLastEdit.IsRunning)
                {
                    TimeSpan delay = Spacing - TimeSinceLastEdit.Elapsed;
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay);
                }

                await message.ModifyAsync(change => change.Embed = embed);
            }
            finally
            {
                TimeSinceLastEdit.Restart();
                EditLock.Release();
            }
        }
    }
}
