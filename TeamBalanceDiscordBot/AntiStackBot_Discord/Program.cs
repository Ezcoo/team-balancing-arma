using AntiStackBot_Discord;
using Discord;
using Discord.WebSocket;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Discord.Net;

namespace A2WASPDiscordBot_Windows_App
{
    public class Program
    {
        private static DiscordSocketClient _client;
        private static EmbedBuilder _embedBuilder;
        private static int statusLoopRunning;
        private const string MatchStartingText = "\n**A new match is currently starting!**";

        public static Task Main(string[] args) => new Program().MainAsync();

        public async Task MainAsync()
        {
            _embedBuilder = new EmbedBuilder
            {
                // Embed property can be set within object initializer
                Title = "",
                Description = ""
            };

            _client = GlobalVariables.client;

            LoggingService loggingService = new LoggingService(_client);

            //  You can assign your bot token to a string, and pass that in to connect.
            //  This is, however, insecure, particularly if you plan to have your code hosted in a public repository.

            // Some alternative options would be to keep your token in an Environment Variable or a standalone file.
            string token = GlobalVariables.BotToken1;

            await _client.LoginAsync(TokenType.Bot, token);
            await _client.StartAsync();

            // _client.MessageUpdated += MessageUpdated;

            Log.Write("Initializing the bot...", LogLevel.INFO);

            _client.Ready += OnReadyAsync;

            // Block this task until the program is closed.
            await Task.Delay(-1);
        }

        private static Task OnReadyAsync()
        {
            Log.Write("Bot is ready!", LogLevel.IMPORTANT);
            if (Interlocked.Exchange(ref statusLoopRunning, 1) != 0)
                return Task.CompletedTask;

            // Run the long loop in the background so the gateway thread is never blocked.
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunStatusLoopAsync();
                }
                catch (Exception ex)
                {
                    Log.Write("Status loop crashed: " + ex, LogLevel.ERROR);
                }
                finally
                {
                    Interlocked.Exchange(ref statusLoopRunning, 0);
                }
            });

            return Task.CompletedTask;
        }

        private static async Task RunStatusLoopAsync()
        {
            const int UpdateIntervalMs = 5100;
            const int HistorySearchLimit = 100;

            await Task.Delay(UpdateIntervalMs); // small initial delay, optional

            ulong channelId = GlobalVariables.ConvertIDtoULong(GlobalVariables.GuildChannel1);
            Log.Write($"Looking up channel id: {channelId}", LogLevel.INFO);

            var channel = _client.GetChannel(channelId) as IMessageChannel;
            if (channel == null)
            {
                Log.Write("Channel not found / not IMessageChannel (check GuildChannel1 id).", LogLevel.ERROR);
                return;
            }

            ulong notifyChannelId = GlobalVariables.ConvertIDtoULong(GlobalVariables.NotifyChannel1);
            IMessageChannel notifyChannel = channel;
            if (notifyChannelId != 0)
            {
                var resolvedNotifyChannel = _client.GetChannel(notifyChannelId) as IMessageChannel;
                if (resolvedNotifyChannel != null)
                {
                    notifyChannel = resolvedNotifyChannel;
                }
                else
                {
                    Log.Write("notifyChannel not found / not IMessageChannel; falling back to the status channel for pings.", LogLevel.ERROR);
                }
            }

            IUserMessage statusMessage = null;
            string lastStatusContent = null;
            DateTimeOffset nextStatusTimestampRefresh = DateTimeOffset.MinValue;

            while (true)
            {
                try
                {
                    // If we don't have a message to edit yet (or it was deleted), try to find one. If none exists, send a new one.
                    if (statusMessage == null)
                    {
                        statusMessage = await GetOrCreateStatusMessageAsync(channel, HistorySearchLimit);
                        lastStatusContent = null;
                    }

                    if (channel is SocketTextChannel textChannel)
                        AntiStackDiagnostics.Start(_client, textChannel, statusMessage.Id);

                    string statusContent = GetMessage(includeUpdated: false);
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (statusContent != lastStatusContent || now >= nextStatusTimestampRefresh)
                    {
                        var statusEmbed = _embedBuilder
                            .WithFooter(footer => footer.Text = "Thank you for balancing the teams! Good luck – and have fun! :)")
                            .WithTitle("TEAM BALANCE")
                            .WithDescription(WithStatusUpdateTime(statusContent, now))
                            .WithTimestamp(now)
                            .Build();

                        await DiscordMessageEdits.UpdateEmbedAsync(statusMessage, statusEmbed);
                        lastStatusContent = statusContent;
                        nextStatusTimestampRefresh = now.AddMinutes(1);
                    }

                    int totalPlayers = PlayerList.GetTotalPlayerCount();
                    await ThresholdNotifier.CheckAndNotifyAsync(notifyChannel, totalPlayers);

                    await NotificationMessageCleanup.SweepAsync();

                    await Task.Delay(UpdateIntervalMs);
                }
                catch (HttpException httpEx)
                {
                    // Common cases:
                    // - Missing Access / Missing Permissions
                    // - Unknown Message (message deleted) -> reacquire / re-send
                    Log.Write("Update failed (HTTP): " + httpEx, LogLevel.ERROR);

                    // If the message was deleted, Discord usually returns "Unknown Message" (10008).
                    // In that case, clear the cached message so we'll search/send again.
                    if (httpEx.DiscordCode == DiscordErrorCode.UnknownMessage)
                    {
                        statusMessage = null;
                    }

                    await Task.Delay(5000); // backoff before retry
                }
                catch (Exception ex)
                {
                    Log.Write("Update failed: " + ex, LogLevel.ERROR);
                    await Task.Delay(5000); // backoff before retry
                }
            }
        }

        /// <summary>
        /// Reuses the bot's regular balance embed in the channel, or posts it if missing.
        /// </summary>
        private static async Task<IUserMessage> GetOrCreateStatusMessageAsync(IMessageChannel channel, int historyLimit)
        {
            const string PersistKey = "status";

            bool IsStatusMessage(IUserMessage message) =>
                message?.Author?.Id == _client.CurrentUser.Id && !message.Components.Any()
                && message.Embeds.Any(embed => embed.Title is "TEAM BALANCE" or "TEAM SKILL BALANCE");

            var persisted = await PersistedMessageLookup.TryGetAsync(PersistKey, channel);
            if (IsStatusMessage(persisted))
            {
                Log.Write($"Reusing persisted status message (id={persisted.Id}).", LogLevel.INFO);
                return persisted;
            }

            try
            {
                var msgs = await channel.GetMessagesAsync(historyLimit).FlattenAsync();

                var existing = msgs
                    .OfType<IUserMessage>()
                    .Where(IsStatusMessage)
                    .OrderByDescending(m => m.Timestamp)
                    .FirstOrDefault();

                if (existing != null)
                {
                    Log.Write($"Reusing existing bot message (id={existing.Id}) in channel.", LogLevel.INFO);
                    PersistedMessageLookup.Save(PersistKey, channel.Id, existing.Id);
                    return existing;
                }
            }
            catch (Exception ex)
            {
                // If we cannot read history (missing permission), fall back to sending a new message.
                Log.Write("Failed to read channel history; will send a new status message. Error: " + ex, LogLevel.ERROR);
            }

            _embedBuilder
                .WithFooter(footer => footer.Text = "Thank you for balancing the teams! Good luck – and have fun! :)")
                .WithTitle("TEAM SKILL BALANCE")
                .WithDescription(GetMessage())
                .WithCurrentTimestamp();

            Log.Write("No existing bot messages found; sending a new status message.", LogLevel.INFO);
            var sent = await channel.SendMessageAsync(" ", embed: _embedBuilder.Build());
            PersistedMessageLookup.Save(PersistKey, channel.Id, sent.Id);
            return sent;
        }




        private static async Task MessageCreate()
        {
            Thread.Sleep(5100);

            // Add your channel here
            IMessageChannel channel = _client.GetChannel(GlobalVariables.ConvertIDtoULong(GlobalVariables.GuildChannel1)) as IMessageChannel;
            string messageString = " ";

            _embedBuilder
                .WithFooter(footer => footer.Text = "Thank you for balancing the teams! Good luck – and have fun! :) \n\nThis status was updated: ")
                .WithTitle("TEAM SKILL BALANCE")
                .WithDescription(GetMessage())
                .WithCurrentTimestamp();

            // Send a message 'message' to channel 'channel' here
            Task<IUserMessage> messageEmbed = channel.SendMessageAsync(messageString, false, _embedBuilder.Build());

            IUserMessage result = messageEmbed.Result;

            while (true)
            {
                await MessageUpdate(result);
            }
        }

        private static async Task MessageUpdate(IUserMessage originalMessage)
        {
            Thread.Sleep(6100);

            if (originalMessage.Author.Id == _client.CurrentUser.Id)
            {
                await originalMessage.RemoveAllReactionsAsync();

                _embedBuilder
                    .WithFooter(footer => footer.Text = "Thank you for balancing the teams! Good luck – and have fun! :) \n\n")
                    .WithTitle("TEAM SKILL BALANCE")
                    .WithDescription(GetMessage());
                //.WithTimestamp();

                await DiscordMessageEdits.UpdateEmbedAsync(originalMessage, _embedBuilder.Build());
            }
        }

        private static string GetMessage(bool includeUpdated = true)
        {
            string message = "";

            string currentMap = Match.GetMap();
            if (currentMap == "None")
            {
                message = MatchStartingText;
            }
            else
            {
                int? requiredSide = Match.GetRequiredJoinSide();
                if (!requiredSide.HasValue)
                {
                    message = "\n**Team recommendation unavailable.**";
                }
                else
                {
                    switch (requiredSide.Value)
                    {
                        case 0:
                            message = "\n" + PlayerList.GetSideEmote(Side.WEST) + "Join either side." + PlayerList.GetSideEmote(Side.EAST);
                            break;
                        case 1:
                            message = "\nJoin " + PlayerList.GetSideEmote(Side.WEST) + " **BLUFOR**.";
                            break;
                        case 2:
                            message = "\nJoin " + PlayerList.GetSideEmote(Side.EAST) + " **OPFOR**.";
                            break;
                    }
                }

                message +=
                    "\n\nPlayers ingame: "
                    + "**"
                    + (PlayerList.GetPlayerCountOnSide(Side.WEST) + PlayerList.GetPlayerCountOnSide(Side.EAST))
                    + "**";


                if (currentMap == "Chernarus")
                {
                    message += "\n\nCurrent map: "
                    + "**"
                    + currentMap + " :park:"
                    + "**";
                }
                else if (currentMap == "Takistan")
                {
                    message += "\n\nCurrent map: "
                   + "**"
                   + currentMap + " :desert:"
                   + "**";
                }
            }

            return includeUpdated ? WithStatusUpdateTime(message, DateTimeOffset.UtcNow) : message;
        }

        private static string WithStatusUpdateTime(string content, DateTimeOffset updatedAt)
        {
            if (content == MatchStartingText)
                return content;

            return $"{content}\n\nThis status was updated: <t:{updatedAt.ToUnixTimeSeconds()}:R>\n";
        }
    }
}
