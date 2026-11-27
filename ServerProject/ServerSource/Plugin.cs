using Barotrauma.Items.Components;
using Barotrauma.LuaCs.Events;
using Barotrauma.Networking;
using HarmonyLib;

namespace SoundproofWalls
{
    public partial class Plugin : IAssemblyPlugin
    {
        static bool ReceivedConfig = false; // Has the server recieved any client config
        static float LastConfigRequestTime = 0;
        static string LastConfigString = DISABLED_CONFIG_VALUE;
        static byte LastConfigSenderID = 1;

        public void InitServer()
        {
            LuaCsSetup.Instance.Networking.Receive(SERVER_RECEIVE_CONFIG, (object[] args) =>
            {
                // Unpack message.
                IReadMessage msg = (IReadMessage)args[0];
                string data = msg.ReadString();
                string configString = DataAppender.RemoveData(data, out bool manualUpdate, out byte configSenderId);

                bool isFirstConfig = !ReceivedConfig;

                // Prevent automatic updates (when another admin connects to the server) from overriding an existing config unless they manually change a setting.
                if (manualUpdate || isFirstConfig) { LastConfigSenderID = configSenderId; }

                // Return early if automatic update from different config sender.
                if (!manualUpdate && LastConfigSenderID != configSenderId) { return; }

                // Label the config as a manual update if it's the first config. Fixes "unknown" name bug in menu after first upload.
                string newConfigData = DataAppender.AppendData(configString, manualUpdate || isFirstConfig, configSenderId);

                // Update values.
                if (isFirstConfig)
                {
                    ReceivedConfig = true;
                }
                else
                {
                    // Return early if the config recieved is identical.
                    if (LastConfigString == configString) { return; }
                }
                LastConfigString = configString;

                // Send config to all clients.
                IWriteMessage response = LuaCsSetup.Instance.Networking.Start(CLIENT_RECEIVE_CONFIG);
                response.WriteString(newConfigData);
                LuaCsSetup.Instance.Networking.Send(response);

                if (isFirstConfig && ReceivedConfig)
                {
                    string updaterName = GameMain.NetworkMember.ConnectedClients.FirstOrDefault(client => client.SessionId == configSenderId)?.Name ?? "unknown";
                    LuaCsLogger.Log($"[Soundproof Walls][Server] Sync server started with config from \"{updaterName}\"", Color.LimeGreen);
                }
            });

            // Clients can request the latest version of the config from the server.
            LuaCsSetup.Instance.Networking.Receive(SERVER_SEND_CONFIG, (object[] args) =>
            {
                IReadMessage msg = (IReadMessage)args[0];
                byte requesterId = msg.ReadByte();
                Client? requesterClient = GameMain.NetworkMember.ConnectedClients.FirstOrDefault(client => client.SessionId == requesterId);

                if (requesterClient == null) { return; }

                // No config has been uploaded yet.
                if (!ReceivedConfig)
                {
                    LuaCsLogger.Log($"[SoundproofWalls][Server] \"{requesterClient.Name}\" requested the server config before it was uploaded", color: Color.Yellow);
                    return;
                }

                string newConfigData = DataAppender.AppendData(LastConfigString, false, LastConfigSenderID);

                // Send new config to requesting client.
                IWriteMessage response = LuaCsSetup.Instance.Networking.Start(CLIENT_RECEIVE_CONFIG);
                response.WriteString(newConfigData);
                LuaCsSetup.Instance.Networking.Send(response, requesterClient.Connection);
            });

            // Requests the host, or first admin to connect, for their config until it is recieved.
            LuaCsSetup.Instance.Hook.Add("think", "spw_serverupdate", (object[] args) =>
            {
                if (!ReceivedConfig && Timing.TotalTime > LastConfigRequestTime + 10)
                {
                    LastConfigRequestTime = (float)Timing.TotalTime;
                    foreach (Client client in GameMain.NetworkMember.ConnectedClients)
                    {
                        if (client.Connection == GameMain.Server.OwnerConnection || client.HasPermission(ClientPermissions.Ban))
                        {
                            IWriteMessage message = LuaCsSetup.Instance.Networking.Start(CLIENT_SEND_CONFIG);
                            LuaCsSetup.Instance.Networking.Send(message, client.Connection);
                            //LuaCsLogger.Log("Server: requesting config...");
                            break;
                        }
                    }
                }
                return null;
            });

            try
            {
                // VoipServer CanReceive prefix REPLACEMENT.
                // Used to increase the maximum range a voice can be received so it can be heard through hydrophones.
                harmony.Patch(
                    typeof(VoipServer).GetMethod(nameof(VoipServer.CanReceive), BindingFlags.Static | BindingFlags.NonPublic),
                    new HarmonyMethod(typeof(Plugin).GetMethod(nameof(SPW_VoipServer_CanReceive))));
            }
            catch (Exception ex) { LuaCsLogger.Log($"[SoundproofWalls] Server failed to load CanReceive() patch, {ex}"); }

        }

        // Allows the sending of distance voices to clients so they can be picked up with hydrophones.
        // TODO This could be exploited using client-side cheats. But the only benefit of this cheat would be hearing people that are far away and idk why anyone would want that.
        public static bool SPW_VoipServer_CanReceive(Client sender, Client recipient, out float distanceFactor, out bool isRadio, ref bool __result)
        {
            
            distanceFactor = 0.0f;
            isRadio = false;

            // Positioned before the mute block to mirror the source code.
            if (Screen.Selected != GameMain.GameScreen)
            { __result = true; return false; }

            // No one can hear muted players.
            if (sender.Muted)
            { __result = false; return false; }

            bool recipientSpectating = recipient.Character == null || recipient.Character.IsDead;
            bool senderSpectating = sender.Character == null || sender.Character.IsDead;

            //non-spectators cannot hear spectators, and spectators can always hear spectators
            if (senderSpectating)
            { __result = recipientSpectating; return false; }

            //sender can't speak
            if (sender.Character != null && sender.Character.SpeechImpediment >= 100.0f)
            { __result = false; return false; }

            //check if the message can be sent via radio
            WifiComponent recipientRadio = null;
            if (!sender.VoipQueue.ForceLocal &&
                ChatMessage.CanUseRadio(sender.Character, out WifiComponent senderRadio) &&
                (recipientSpectating || ChatMessage.CanUseRadio(recipient.Character, out recipientRadio)))
            {

                bool? canUse = null;
                LuaCsSetup.Instance.EventService.PublishEvent<IEventCanUseVoiceRadio>(x => canUse = x.OnCanUseVoiceRadio(sender, recipient) ?? canUse);

                if (canUse != null)
                { __result = canUse.Value; return false; }

                if (recipientSpectating)
                {
                    isRadio = true;

                    if (recipient.SpectatePos == null)
                    { __result = true;  return false; }

                    distanceFactor = MathHelper.Clamp(Vector2.Distance(sender.Character.WorldPosition, recipient.SpectatePos.Value) / senderRadio.Range, 0.0f, 1.0f);
                    __result = distanceFactor < 1.0f; return false;
                }
                else if (recipientRadio != null && recipientRadio.CanReceive(senderRadio))
                {
                    isRadio = true;

                    distanceFactor = MathHelper.Clamp(Vector2.Distance(sender.Character.WorldPosition, recipient.Character.WorldPosition) / senderRadio.Range, 0.0f, 1.0f);
                    __result = true; return false;
                }
            }

            float range = 1.0f;
            LuaCsSetup.Instance.EventService.PublishEvent<IEventChangeLocalVoiceRange>(x => range = x.OnChangeLocalVoiceRange(sender, recipient) ?? range);

            // Add an arbitrary 200m range boost on clients receiving voice packets.
            // This is a cheap fix to hear distant players through the hydrophones by processing it client-side.
            float maxHydrophoneRange = 20000;
            float maxAudibleVoiceRange = ChatMessage.SpeakRangeVOIP + maxHydrophoneRange;

            if (recipientSpectating)
            {
                if (recipient.SpectatePos == null)
                { __result = true; return false; }

                distanceFactor = MathHelper.Clamp(Vector2.Distance(sender.Character.WorldPosition, recipient.SpectatePos.Value) / maxAudibleVoiceRange, 0.0f, 1.0f);
                __result = distanceFactor < 1.0f;
            }
            else
            {
                //otherwise do a distance check
                float garbleAmount = ChatMessage.GetGarbleAmount(recipient.Character, sender.Character, maxAudibleVoiceRange, obstructionMultiplier: 0);
                distanceFactor = garbleAmount;
                __result = distanceFactor < 1.0f;
            }
            return false;
        }
    }
}

