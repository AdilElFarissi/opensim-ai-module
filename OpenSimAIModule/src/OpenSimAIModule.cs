/*
* MIT License
* 
* Copyright (c) 2026 Adil El Farissi @ https://github.com/AdilElFarissi
* 
* Permission is hereby granted, free of charge, to any person obtaining a copy
* of this software and associated documentation files (the "Software"), to deal
* in the Software without restriction, including without limitation the rights
* to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
* copies of the Software, and to permit persons to whom the Software is
* furnished to do so, subject to the following conditions:
* 
* The above copyright notice, this permission notice and the "Credits" variable (see 
* the end of code) shall be included in all copies or substantial portions of the 
* Software.
* 
* THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
* IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
* FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
* AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
* LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
* OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
* SOFTWARE.
*/

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.ImportExport.Collada14;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.ScriptEngine.Interfaces;
using OpenSim.Region.ScriptEngine.Shared.Api;
using LSL_Float = OpenSim.Region.ScriptEngine.Shared.LSL_Types.LSLFloat;
using LSL_Integer = OpenSim.Region.ScriptEngine.Shared.LSL_Types.LSLInteger;
using LSL_Key = OpenSim.Region.ScriptEngine.Shared.LSL_Types.LSLString;
using LSL_List = OpenSim.Region.ScriptEngine.Shared.LSL_Types.list;
using LSL_Rotation = OpenSim.Region.ScriptEngine.Shared.LSL_Types.Quaternion;
using LSL_String = OpenSim.Region.ScriptEngine.Shared.LSL_Types.LSLString;
using LSL_Vector = OpenSim.Region.ScriptEngine.Shared.LSL_Types.Vector3;

[assembly: Addin("OpenSimAIModule", "1.0")]
[assembly: AddinDependency("OpenSim.Region.Framework", OpenSim.VersionInfo.VersionNumber)]

namespace OpenSim.Region.OptionalModules.AI
{
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "OpenSimAIModule")]
    public class OpenSimAIModule : ISharedRegionModule
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private readonly HttpClient m_httpClient = new();
        private readonly List<Scene> m_scenes = [];
        
        private string m_apiUrl = "https://openrouter.ai/api/v1/responses";
        private string m_apiKey = string.Empty;
        private string m_modelName = "openrouter/free";
        private string m_fallbackModelName = string.Empty;
        private bool m_enabled = false;
        private bool m_isMonetized = false;
        private int m_pricePerRequest = 0;
        private bool m_isPrivate = true;
        private bool m_AllowPublicChat = true;
        private UUID m_bankerUuid = UUID.Zero;
        
        private IScriptModuleComms m_scriptComms;
        private IMessageTransferModule m_msgTransferModule;
        private INPCModule m_npcModule = null;
        private IMoneyModule m_money = null;
        private static readonly UUID chatBotID = new(UUID.Random());
        private static readonly string chatBotName = "OpenSim AI";
        private class ChatTurn
        {
            public string role { get; set; }
            public string content { get; set; }
        }

        private readonly ConcurrentDictionary<UUID, (UUID hostID, UUID scriptID, string expertise, string customPrompt)> m_npcList = new();
        private static readonly ConcurrentDictionary<UUID, List<ChatTurn>> m_userHistories = new();  
        private const int MAX_HISTORY_TURNS = 10;
        private DateTime m_suspendUntil = DateTime.MinValue;
        private int remainingLimit = 50;
        private readonly object m_lockSuspend = new();

        public string Name => "OpenSimAIModule";
        public Type ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
            IConfig config = source.Configs["OpenSimAI"];
            if (config == null) return;

            m_enabled = config.GetBoolean("Enabled", false);
            if (!m_enabled) return;

            m_apiKey = config.GetString("ApiKey", "");
            if(string.IsNullOrEmpty(m_apiKey))
            {
                m_log.Error("[OpenSimAI]: Missing API key!");
                return;
            }
            m_apiUrl = config.GetString("ApiUrl", m_apiUrl);
            m_modelName = config.GetString("ModelName", m_modelName);
            m_fallbackModelName = config.GetString("FallbackModelName", string.Empty);
            m_isMonetized = config.GetBoolean("EnableMonetization", false);
            m_pricePerRequest = config.GetInt("PricePerRequest", 0);
            m_isPrivate = config.GetBoolean("IsPrivate", true);
            m_AllowPublicChat = config.GetBoolean("AllowPublicChat", true);

            string bankerUuidStr = config.GetString("BankerUUID", UUID.ZeroString);
            if(bankerUuidStr == UUID.ZeroString || !UUID.TryParse(bankerUuidStr, out m_bankerUuid))
            {
                m_isMonetized = false;
            }

            m_httpClient.Timeout = TimeSpan.FromSeconds(120);
            m_httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {m_apiKey}");
        }

        public void AddRegion(Scene scene)
        {
            
            if (!m_enabled) return;

            lock (m_scenes)
            {
                if (!m_scenes.Contains(scene))
                {
                    m_scenes.Add(scene);
                }
            }

            scene.EventManager.OnChatFromClient += OnNewPublicChatMessage;
            scene.EventManager.OnMakeRootAgent += OnMakeAgent;
            scene.EventManager.OnMakeChildAgent += OnMakeAgent;
            scene.EventManager.OnNewClient += OnNewClient;
            scene.EventManager.OnClientClosed  += CleanMemoryOnClientClosed;
        }

        public void RemoveRegion(Scene scene)
        {
            if (!m_enabled) return;
            lock (m_scenes)
            {
                if (m_scenes.Contains(scene))
                {
                    m_scenes.Remove(scene);
                }
            }
            scene.EventManager.OnChatFromClient -= OnNewPublicChatMessage;
            scene.EventManager.OnMakeRootAgent -= OnMakeAgent;
            scene.EventManager.OnMakeChildAgent -= OnMakeAgent;
            scene.EventManager.OnNewClient -= OnNewClient;
            scene.EventManager.OnClientClosed -= CleanMemoryOnClientClosed;
        }

        public void RegionLoaded(Scene scene)
        {
            if (!m_enabled) return;

            m_msgTransferModule = scene.RequestModuleInterface<IMessageTransferModule>();
            
            m_npcModule = scene.RequestModuleInterface<INPCModule>();

            m_scriptComms = scene.RequestModuleInterface<IScriptModuleComms>();
			m_scriptComms?.RegisterScriptInvocations(this);

            m_money = scene.RequestModuleInterface<IMoneyModule>();
        }

        public void PostInitialise() { }
        
        public void Close() { m_httpClient.Dispose(); }
       
        #region  Events handlers
        
        private void OnNewClient(IClientAPI client)
        {
            client.OnInstantMessage += OnClientInstantMessage;
        }

        private void OnMakeAgent(ScenePresence presence)
        {
            if (m_isPrivate && !IsEstateOwner(presence.Scene, presence.ControllingClient.AgentId)) return;
            
            if(m_userHistories.ContainsKey(presence.ControllingClient.AgentId) || presence.IsNPC) return;
            
            Task.Run(async () =>
            {
                await Task.Delay(5000); 
                if (presence != null && m_msgTransferModule != null)
                {
                    string welcomeMsg = $"Hello {presence.Name} ! Welcome to {presence.ControllingClient.Scene.RegionInfo.RegionName}. I'm your OpenSim AI companion and copilot, designed to help you, answer your questions, and entertain you when you have nothing else to do...\n\nYou can interact with me via the public chat by starting your request or question with (@AI:) and summon me in private chat with (@AI: private). You can also clean this discussion cache by sending (clear) or (reset) keywords.\n\nPlease, ask your question in your language ! I will answer you in the same language...\n\nNote: You don't need to use (@AI:) keyword in this private chat window!\n{(m_isMonetized ? $"Warning!: Unfortunately, the private AI service is not free... The system will deduce from your balance {m_pricePerRequest} currency unit per request. Use with moderation!\n" : "")}";
                    SendInstantMessage(presence.UUID, "\n" + welcomeMsg);
                    m_userHistories.GetOrAdd(presence.ControllingClient.AgentId, new List<ChatTurn>());
                }
            });
        }

        private void CleanMemoryOnClientClosed(UUID agentId, Scene scene)
        {
            m_userHistories.TryRemove(agentId, out _);
            m_npcList.TryRemove(agentId, out _);
        }

        private void OnClientInstantMessage(IClientAPI client, GridInstantMessage im)
        { 
            UUID agent = new(im.toAgentID);
            UUID senderUuid = new(im.fromAgentID);
            bool isEstateOwner = IsEstateOwner((Scene)client.Scene, senderUuid);
            if (m_isPrivate && !isEstateOwner) return;

            if ((agent == chatBotID || m_npcList.ContainsKey(agent)) && im.dialog == (byte)InstantMessageDialog.MessageFromAgent)
            {
                string userPrompt = im.message.Trim();
                
                if (string.IsNullOrEmpty(userPrompt)) return;

                // kung-fu to bypass the presence detector...
                im.dialog = (byte)InstantMessageDialog.StartTyping;

                if (userPrompt.Equals("clear", StringComparison.CurrentCultureIgnoreCase) || userPrompt.Equals("reset", StringComparison.CurrentCultureIgnoreCase))
                {
                    m_userHistories.TryRemove(senderUuid, out _);
                    if (m_npcList.ContainsKey(agent))
                    {
                        SendInstantMessageFromNPC(agent, senderUuid, "\nThis private discussion cache was successfully removed.");
                        return;
                    }

                    SendInstantMessage(senderUuid, "\nThis private discussion cache was successfully removed.");
                    return;
                }

                if (userPrompt.Equals("credits", StringComparison.CurrentCultureIgnoreCase))
                {
                    if (m_npcList.ContainsKey(agent))
                    {
                        SendInstantMessageFromNPC(agent, senderUuid, $"{Credits}");
                        return;
                    }

                    SendInstantMessage(senderUuid, $"{Credits}");
                    return;
                }

                UUID npcOwner = m_npcModule.GetOwner(agent);

                if (npcOwner == senderUuid)
                {
                    if (userPrompt.StartsWith("#expertise:", StringComparison.CurrentCultureIgnoreCase))
                    {
                        string expertise = userPrompt.Substring(11).Trim().ToLower();

                        if (expertise == "list")
                        {
                            SendInstantMessageFromNPC(agent, senderUuid, $"{ExpertiseList}");
                            return;
                        }

                        if (SystemPrompts.ContainsKey(expertise))
                        {
                            if (UpdateNpcExpertise(agent, expertise, string.Empty))
                                SendInstantMessageFromNPC(agent, senderUuid, $"Expertise successfully changed to: {expertise}.");
                        
                            return;
                        }
                        else
                        {
                            SendInstantMessageFromNPC(agent, senderUuid,$"\nUnknown expertise: {expertise}.\n\n {ExpertiseList}");
                            return;
                        }
                    }

                    if (userPrompt.StartsWith("#update-prompt:", StringComparison.CurrentCultureIgnoreCase))
                    {
                        string prompt = userPrompt.Substring(15).Trim();
                        if (!string.IsNullOrEmpty(prompt))
                        {
                            if (UpdateNpcExpertise(agent, m_npcList[agent].expertise, prompt))
                                SendInstantMessageFromNPC(agent, senderUuid, $"Custom prompt successfully changed to:\n{prompt}.");
                        
                            return;
                        }
                    }

                    if (userPrompt.StartsWith("#cmd:", StringComparison.CurrentCultureIgnoreCase))
                    {
                        string cmd = userPrompt.Substring(5).Trim();
                        if (!ProcessSmartNPCCommand(agent, cmd))
                        {
                            SendInstantMessageFromNPC(agent, senderUuid, $"Error: Unknown command or wrong/missing parameters : '{userPrompt}'");
                        }
                        return;
                    }
                }

                if (m_money != null && m_isMonetized && !isEstateOwner && m_bankerUuid != UUID.Zero)
                {
                    if (!m_money.AmountCovered(client.AgentId, m_pricePerRequest))
                    {
                        client.SendAgentAlertMessage("You do not have enough money to use AI service! Please, load some funds and retry...", false);
                        return;
                    }
                }

                Task.Run(async () =>
                {
                    string expertise = m_npcList[agent].expertise;
                    try
                    {
                        if (string.IsNullOrEmpty(expertise))
                        {
                            expertise = "default";
                        }

                        string systemInstructions = !string.IsNullOrEmpty(m_npcList[agent].customPrompt)
                                                  ? m_npcList[agent].customPrompt
                                                  : GetSystemPromptByExpertise(expertise);

                        string aiResponse = await GenerateTextAsync(senderUuid, userPrompt, systemInstructions, 0, 0.2);

                        List<string> blocks = SplitTextIntoBlocks(aiResponse, 1000);

                        foreach (string block in blocks)
                        {
                            if(m_npcList.ContainsKey(agent))
                                SendInstantMessageFromNPC(agent, senderUuid, "\n" + block);
                            else
                                SendInstantMessage(senderUuid, "\n" + block);
                            
                            await Task.Delay(300);
                        }

                        if (m_isMonetized && !isEstateOwner && m_bankerUuid != UUID.Zero && blocks.Count > 0 && !aiResponse.StartsWith("Error:"))
                            m_money?.MoveMoney(senderUuid, m_bankerUuid, m_pricePerRequest, "AI Service Request Fee");
                    }
                    catch (Exception ex)
                    {
                        m_log.Error($"[OpenSim AI] Error during asynchronous processing : {ex.Message} \n {ex.StackTrace}");
                    }
                });
            }
        }

        private void OnNewPublicChatMessage(object sender, OSChatMessage e)
        {
            Scene scene = (Scene)e.Scene;
            if (m_isPrivate && !IsEstateOwner(scene, e.Sender.AgentId)) return;

            if (e.Channel == 0 && e.Message.Trim().StartsWith("@AI:", StringComparison.InvariantCulture))
            {
                string userPrompt = e.Message.Substring(4).Trim();

                if (string.IsNullOrEmpty(userPrompt)) return;

                if (userPrompt.Equals("private", StringComparison.CurrentCultureIgnoreCase))
                {
                    SendInstantMessage(e.Sender.AgentId, $"\nHey {e.Sender.Name}, I'm your OpenSim AI companion and copilot, designed to help you, answer your questions, and entertain you when you have nothing else to do...\n\nPlease, ask your question in your language ! I will answer you in the same language...\nNote: You don't need to use (@AI:) keyword in this private chat window!\n {(m_isMonetized ? $"Warning!: Unfortunately, the AI service is not free for us and by extension, it's not for you either... The system will deduce from your balance {m_pricePerRequest} currency unit per request. Use with moderation!\n" : "\n")}");
                    return;
                }
                
                if (userPrompt.Equals("credits", StringComparison.CurrentCultureIgnoreCase))
                {
                    scene.SimChat(Utils.StringToBytes(Credits), ChatTypeEnum.Owner, 0, e.Position, chatBotName, e.SenderUUID, false);
                    return;
                }

                if(!m_AllowPublicChat && !IsEstateOwner(scene, e.Sender.AgentId))
                {
                    scene.SimChat(Utils.StringToBytes("\nSorry, the AI service is disabled in the public chat!.\nPlease, try the private chat using (@AI: private)."), ChatTypeEnum.Owner, 0, e.Position, chatBotName, e.SenderUUID, false);
                    return;
                }

                Task.Run(async () =>
                {
                    string systemInstructions = GetSystemPromptByExpertise("default");
                    
                    string aiResponse = await GenerateTextAsync(UUID.Zero, userPrompt, systemInstructions, 1024, 0.2);

                    List<string> blocks = SplitTextIntoBlocks(aiResponse, 1000);

                    foreach (string block in blocks)
                    {
                        scene.SimChat(Utils.StringToBytes("\n" + block), ChatTypeEnum.Owner, 0, e.Position, chatBotName, e.SenderUUID, false);
                        await Task.Delay(300);
                    }
                });
            }
        }
       
        #endregion
        #region Script Functions

        [ScriptInvocation]
        public string osCreateSmartNPC(UUID hostID, UUID scriptID, string firstName, string lastName, Vector3 position, string notecardName, string expertise, string customPrompt)
        {
            if (!m_enabled) return UUID.ZeroString;

            var objectData = GetObjectData(hostID);
            if (m_isPrivate && !objectData[hostID].isOwnerEstateOwner) return UUID.ZeroString;

            UUID owner = objectData[hostID].OwnerID;
            Scene activeScene = objectData[hostID].Scene ?? null;  
            SceneObjectPart sop = objectData[hostID].SceneObjectPart ?? null;
            string appearanceLines = string.Empty;

            if (string.IsNullOrEmpty(expertise)){ expertise = "default"; }

            try
            {
                if (!activeScene.Permissions.CanRezObject(1, owner, position))
                {
                    return UUID.ZeroString;
                }

                TaskInventoryItem item = sop.Inventory.GetInventoryItem(notecardName);
				if (item == null){ return UUID.ZeroString; }

                if (item.Type == (int)AssetType.Notecard)
                {
                    AssetBase asset = activeScene.AssetService.Get(item.AssetID.ToString());
                    if (asset != null)
                    {
                        string[] lines = SLUtil.ParseNotecardToArray(asset.Data);
                        if (lines != null)
                        {
                            appearanceLines = string.Join("\n", lines);
                        }
                    }
                }

                OSDMap appOsd = OSDParser.DeserializeLLSDXml(appearanceLines) as OSDMap;

                AvatarAppearance appearance = new();
                appearance.Unpack(appOsd);
                
                UUID npcKey = m_npcModule.CreateNPC(firstName, lastName, position, UUID.Random(), owner, string.Empty, UUID.Zero, true, activeScene, appearance);

                if (npcKey != UUID.Zero && !m_npcList.ContainsKey(npcKey) && activeScene.TryGetScenePresence(npcKey, out ScenePresence sp))
                {
                    m_npcList.TryAdd(npcKey, (hostID, scriptID, expertise.ToLower(), customPrompt));
                    sp.SendAvatarDataToAllAgents();
                    return npcKey.ToString();
                }
            }
            catch (Exception ex)
            {
                m_log.Error($"[OpenSim AI] Error while executing osCreateSmartNPC in {hostID} - {owner}: \n- {ex.Message}\n- {ex.StackTrace}");
            }

            return UUID.ZeroString;
        }

        [ScriptInvocation]
        public void osSetSmartNPC(UUID hostID, UUID scriptID, UUID npcKey, string expertise, string customPrompt)
        {
            if (!m_enabled || !m_npcList.ContainsKey(npcKey)) return;
            
            var objectData = GetObjectData(hostID);
            if (m_isPrivate && !objectData[hostID].isOwnerEstateOwner) return;


            if (string.IsNullOrEmpty(expertise)){ expertise = "default"; }

            try
            {
                UUID npcOwner = m_npcModule.GetOwner(npcKey);

                if (npcOwner != UUID.Zero && npcOwner == objectData[hostID].OwnerID)
                {
                    if (UpdateNpcExpertise(npcKey, expertise, customPrompt))
                        SendInstantMessageFromNPC(npcKey, npcOwner,$"Expertise successfully changed to: {expertise}.");
                        return;
                }
            }
            catch (Exception ex)
            {
                m_log.Error($"[OpenSim AI] osSetSmartNPC in {hostID} failed to change expertise for {npcKey}: \n- {ex.Message}\n- {ex.StackTrace}");
                return;
            }
        }
		
        [ScriptInvocation]
        public void osNpcInstantMessage(UUID hostID, UUID scriptID, UUID npcKey, UUID destination, string message)
        {
            if (!m_enabled) return;

            var objectData = GetObjectData(hostID);
            if (m_isPrivate && !objectData[hostID].isOwnerEstateOwner) return;

            if ((destination == UUID.Zero || string.IsNullOrEmpty(message)) && !m_npcList.ContainsKey(npcKey)) return;

            try
            {
                UUID npcOwner = m_npcModule.GetOwner(npcKey);

                if (npcOwner != UUID.Zero && npcOwner == objectData[hostID].OwnerID)
                {
                    SendInstantMessageFromNPC(npcKey, destination, message);
                    return;
                }
            }
            catch (Exception ex)
            {
                m_log.Error($"[OpenSim AI] osNpcInstantMessage in {hostID} failed to send IM from {npcKey} to {destination}:\n- {ex.Message}\n- {ex.StackTrace}");
                return;  
            }
        }

        [ScriptInvocation]
        public void osInstantMessageToNpc(UUID hostID, UUID scriptID, UUID npcKey,  string message)
        {
            if (!m_enabled) return;

            var objectData = GetObjectData(hostID);
            if (m_isPrivate && !objectData[hostID].isOwnerEstateOwner) return;

            if ( string.IsNullOrEmpty(message) && !m_npcList.ContainsKey(npcKey)) return;

            try
            {
                UUID npcOwner = m_npcModule.GetOwner(npcKey);

                if (npcOwner != UUID.Zero && npcOwner == objectData[hostID].OwnerID)
                {
                    SendInstantMessageToNPC(objectData[hostID].SceneObjectPart, npcKey, message);
                    return;
                }                
            }
            catch (Exception ex)
            {
                m_log.Error($"[OpenSim AI] osInstantMessageToNpc in {hostID} failed to send IM to {npcKey} :\n- {ex.Message}\n- {ex.StackTrace}");
                return; 
            }
        }
        
        [ScriptInvocation]
        public string osAI(UUID hostID, UUID scriptID, string systemPrompt, string userPrompt, int maxTokens, float temperature)
        {
            if (!m_enabled) return "OpenSim AI Module disabled.";

            var objectData = GetObjectData(hostID);
            if (m_isPrivate && !objectData[hostID].isOwnerEstateOwner) return "OpenSim AI Module is in Private Mode.";

            if (string.IsNullOrEmpty(userPrompt)) return string.Empty;

            string systemInstructions = !string.IsNullOrEmpty(systemPrompt)
                                     ? systemPrompt
                                     : GetSystemPromptByExpertise("default");
            
            string result = Task.Run(async () => await GenerateTextAsync(UUID.Zero, userPrompt, systemInstructions, maxTokens, double.Parse(temperature.ToString()))).GetAwaiter().GetResult();

            return result;
        }

        #endregion
        #region InstantMessage Communications

        private void SendInstantMessage(UUID targetUser, string message)
        {
            if (m_msgTransferModule == null && (targetUser == UUID.Zero || string.IsNullOrEmpty(message))) return;

            GridInstantMessage im = new()
            {
                fromAgentID = chatBotID.Guid,
                fromAgentName = chatBotName,
                toAgentID = targetUser.Guid,
                dialog = (byte)InstantMessageDialog.MessageFromAgent,
                message = message,
                timestamp = (uint)Util.UnixTimeSinceEpoch(),
                fromGroup = false,
                offline = (byte)0,
                ParentEstateID = 0,
                Position = Vector3.Zero,
                RegionID = UUID.Zero.Guid,
                binaryBucket = []
            };

            m_msgTransferModule.SendInstantMessage(im, delegate(bool success) {});
            return;
        }

        private void SendInstantMessageToNPC(SceneObjectPart sop, UUID npcId, string message)
        {
            UUID npcOwner = m_npcModule.GetOwner(npcId);
            if (m_msgTransferModule == null || !m_npcList.ContainsKey(npcId) || string.IsNullOrEmpty(message) || npcOwner != sop.OwnerID) return;

            GridInstantMessage im = new()
            {
                fromAgentID = sop.OwnerID.Guid,
                fromAgentName = sop.Name,
                toAgentID = npcId.Guid,
                dialog = (byte)InstantMessageDialog.MessageFromObject,
                message = message,
                timestamp = (uint)Util.UnixTimeSinceEpoch(),
                fromGroup = false,
                offline = (byte)0,
                ParentEstateID = sop.Scene.RegionInfo.EstateSettings.EstateID,
                Position = sop.AbsolutePosition,
                RegionID = sop.Scene.RegionInfo.RegionID.Guid,
                binaryBucket = []
            };

            m_msgTransferModule.SendInstantMessage(im, delegate(bool success) {});
            return;
        }

        private void SendInstantMessageFromNPC(UUID npcId, UUID targetUser, string message)
        {
            Scene activeScene = null;
            ScenePresence sp = null;
            
            if (m_msgTransferModule == null) return;

            lock (m_scenes)
            {
                foreach (Scene scene in m_scenes)
                {
                    sp = scene.GetScenePresence(npcId);
                    if (sp != null)
                    {
                        activeScene = scene;
                        break;
                    }
                }
            }

            if (sp == null) return;

            GridInstantMessage im = new()
            {
                fromAgentID = npcId.Guid,
                fromAgentName = chatBotName,
                toAgentID = targetUser.Guid,
                dialog = (byte)InstantMessageDialog.MessageFromAgent,
                message = message,
                RegionID = activeScene.RegionInfo.RegionID.Guid,
            };

            m_msgTransferModule.SendInstantMessage(im, delegate(bool success) {});
            return;
        }

        #endregion
        #region AI Communications

        private async Task<string> GenerateTextAsync(UUID avatarId, string userPrompt, string systemPrompt, int maxTokens, double temperature)
        {
            string currentModel = m_modelName;
            if (DateTime.UtcNow < m_suspendUntil)
            {
                double remainingSeconds = Math.Ceiling((m_suspendUntil - DateTime.UtcNow).TotalSeconds);

                if (currentModel == m_modelName && remainingLimit == 0 && m_fallbackModelName != "")
                {
                    currentModel = m_fallbackModelName;
                }
                else
                {
                    m_log.Warn($"[OpenSim AI] Request rejected locally. Service suspended for {remainingSeconds} secondes.");

                    return $"Error: The AI service is temporarily cooling down. Please try again in {remainingSeconds} seconds...";
                }
            }

            int maxAttempts = 3;
            int currentAttempt = 0;
            
            while (currentAttempt < maxAttempts)
            {
                currentAttempt++;
                
                List<object> messageList = [];
                object[] message =
                [
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                ];

                List<ChatTurn> history = m_userHistories.GetOrAdd(avatarId, new List<ChatTurn>());

                if(avatarId != UUID.Zero)
                {                
                    messageList.Add(new { role = "system", content = systemPrompt });
                    lock (history)
                    {
                        foreach (var turn in history)
                        {
                            messageList.Add(new { role = turn.role, content = turn.content });
                        }
                    }
                    
                    messageList.Add(new { role = "user", content = userPrompt });
                    message = [.. messageList];
                }

                var payload = new
                {
                    model = currentModel,
                    messages = message,
                    temperature = temperature < 2.0 && temperature > 0 ? temperature : 0.1,              
                    max_tokens = maxTokens > 0 ? maxTokens : 4096
                };

                JsonSerializerOptions serializeOptions = new()
                {
                    PropertyNamingPolicy = null,
                    WriteIndented = false
                };

                string jsonPayload = JsonSerializer.Serialize(payload, serializeOptions);

                try
                {
                    HttpRequestMessage request = new(HttpMethod.Post, m_apiUrl);
                    request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", m_apiKey);
                    request.Headers.Add("X-Title", "OpenSim AI Module");

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    using var response = await m_httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                    if (response.IsSuccessStatusCode)
                    {
                        string responseJson = await response.Content.ReadAsStringAsync();

                        if (responseJson.Contains("User Safety:") ||
                            responseJson.Contains("Response Safety:"))
                        {
                            m_log.Warn($"[OpenSim AI] Security false positive detected (Attempts {currentAttempt}/{maxAttempts}). Request resubmit...");
                            await Task.Delay(1000);
                            continue;
                        }

                        using JsonDocument doc = JsonDocument.Parse(responseJson);
                        JsonElement root = doc.RootElement;
                        string contentStr = string.Empty;

                        if (root.TryGetProperty("choices", out JsonElement choices) && choices.GetArrayLength() > 0)
                        {
                            JsonElement firstChoice = choices[0];

                            if (firstChoice.TryGetProperty("message", out JsonElement aiMessage) &&
                                aiMessage.TryGetProperty("content", out JsonElement aiContent))
                            {
                                contentStr = aiContent.GetString().Trim();
                                
                                if (string.IsNullOrEmpty(contentStr))
                                {
                                    m_log.Warn($"[OpenSim AI] Empty response or invalid JSON structure (Attempts: {currentAttempt}/{maxAttempts}). New attempt...");
                                    await Task.Delay(1000);
                                    continue;
                                }  
                            }
                        }
                        
                        lock (history)
                        {
                            history.Add(new ChatTurn { role = "user", content = userPrompt });
                            history.Add(new ChatTurn { role = "assistant", content = contentStr });

                            while (history.Count > MAX_HISTORY_TURNS * 2)
                            {
                                history.RemoveAt(0);
                            }
                        }

                        return contentStr;
                    }

                    if ((int)response.StatusCode == 429)
                    {
                        int retryAfterSeconds = 0;

                        if (response.Headers.TryGetValues("Retry-After", out var values) && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining))
                        {
                            if (int.TryParse(values.FirstOrDefault(), out int parsedSeconds) && parsedSeconds > 0)
                            {
                                retryAfterSeconds = parsedSeconds;
                            }

                            if (int.TryParse(remaining.FirstOrDefault(), out int limit))
                            {
                                remainingLimit = limit;
                            }
                        }

                        lock (m_lockSuspend)
                        {
                            m_suspendUntil = DateTime.UtcNow.AddSeconds(retryAfterSeconds);
                        }

                        m_log.Error($"[OpenSim AI] Request quota or limit reached. Service suspended for {retryAfterSeconds} seconds.");

                        return $"Error: The AI service is temporarily unavailable due to rate limits. Service will resume in {retryAfterSeconds} seconds...";
                    }

                    else if (!response.IsSuccessStatusCode)
                    {
                        string responseerror = await response.Content.ReadAsStringAsync();

                        m_log.Warn($"[OpenSim AI] API Error: {response.StatusCode} - Details: {responseerror}");
                        return "Error: Sorry, a technical error has occurred. Please try again...";
                    }
                }
                catch (Exception e)
                {
                    m_log.Warn($"[OpenSim AI] API Exception: {e.Message} \n {e.StackTrace}");
                    continue;
                }
            }

            return string.Empty;
        }

        #endregion
        #region Helpers

        private static OSSL_Api GetOSSLInstance(Scene scene, SceneObjectPart host, UUID scriptID)
        {
            if (host == null || scene == null) return null;
            
            IScriptEngine scriptEngine = scene.RequestModuleInterface<IScriptModule>() as IScriptEngine;
            if (scriptEngine == null) return null;
            
            TaskInventoryItem scriptItem = host.Inventory.GetInventoryItem(scriptID);
            if (scriptItem == null) return null;

            OSSL_Api ossl = new OSSL_Api();
            ossl.Initialize(scriptEngine, host, scriptItem);

            return ossl;
        }

        private bool ProcessSmartNPCCommand (UUID npc, string chatCommand)
        {            
            UUID hostID = m_npcList[npc].hostID;
            UUID scriptID = m_npcList[npc].scriptID;
            
            var objectData = GetObjectData(hostID);
            Scene scene = objectData[hostID].Scene;
            SceneObjectPart sop = objectData[hostID].SceneObjectPart;
            UUID objectOwner = objectData[hostID].OwnerID;

            if (sop == null || scriptID == null || string.IsNullOrEmpty(chatCommand)) return false;

            UUID npcOwner = m_npcModule.GetOwner(npc);
            if (npcOwner != objectOwner) return false;

            OSSL_Api ossl = GetOSSLInstance(scene, sop, scriptID);
            if (ossl == null)  return false;

            var (cmd, args) = ParseChatCommand(chatCommand);

            LSL_String npcString = npc.ToString();

            switch (cmd.ToLowerInvariant())
            {
                case "say":
                    if (args.Length == 1)
                    {
                        ossl.osNpcSay(npcString, 0, args[0]);
                        return true;
                    }
                    else if (args.Length == 2 && int.TryParse(args[0], out int sayChan)){
                        ossl.osNpcSay(npcString, sayChan, args[1]);
                        return true;
                    }
                    return false;

                case "shout":
                    if (args.Length == 1)
                    {
                        ossl.osNpcShout(npcString, 0, args[0]);
                        return true;
                    }
                    else if (args.Length == 2 && int.TryParse(args[0], out int shoutChan))
                    {
                        ossl.osNpcShout(npcString, shoutChan, args[1]);
                        return true;
                    }
                    return false;

                case "whisper":
                    if (args.Length == 1)
                    {
                        ossl.osNpcWhisper(npcString, 0, args[0]);
                        return true;
                    }
                    else if (args.Length == 2 && int.TryParse(args[0], out int whisperChan))
                    {
                        ossl.osNpcWhisper(npcString, whisperChan, args[1]);
                        return true;
                    }
                    return false;

                case "imto":
                    if (args.Length == 2)
                    {
                        SendInstantMessageFromNPC(npc, new UUID(args[0]), args[1]);
                        return true;
                    }
                    return false;

                case "moveto":
                    if (args.Length == 1)
                    {
                        ossl.osNpcMoveTo(npcString, new LSL_Vector(args[0]));
                        return true;
                    }
                    return false;

                case "movetotarget":
                    if (args.Length == 2 && int.TryParse(args[1], out int moveOpt))
                    {
                        ossl.osNpcMoveToTarget(npcString, new LSL_Vector(args[0]), moveOpt);
                        return true;
                    }
                    return false;

                case "stopmovetotarget":
                    ossl.osNpcStopMoveToTarget(npcString);
                    return true;

                case "teleportto":
                    if (args.Length == 1 && Vector3.TryParse(args[0], out Vector3 d))
                    {
                        ossl.osTeleportAgent(npcString, d, Vector3.Zero);
                        return true;
                    }
                    else if (args.Length == 2 && Vector3.TryParse(args[0], out Vector3 de) && Vector3.TryParse(args[1], out Vector3 l))
                    {
                        ossl.osTeleportAgent(npcString, de, l);
                        return true;
                    }
                    return false;

                case "getpos":
                    string pos = (string)ossl.osNpcGetPos(npcString);
                    if (!string.IsNullOrEmpty(pos))
                    {
                        SendInstantMessageFromNPC(npc, npcOwner, pos);
                        return true;
                    }
                    return false;
                
                case "setrot":
                    if (args.Length == 1)
                    {
                        ossl.osNpcSetRot(npcString, new LSL_Rotation(args[0]));
                        return true;
                    }
                    return false;

                case "getrot":
                    string rot = (string)ossl.osNpcGetRot(npcString);
                    if (!string.IsNullOrEmpty(rot))
                    {
                        SendInstantMessageFromNPC(npc, npcOwner, rot);
                        return true;
                    }
                    return false;

                case "lookat":
                    if (args.Length == 3 && int.TryParse(args[0], out int lookType))
                    {
                        ossl.osNpcLookAt(npcString, lookType, args[1], new LSL_Vector(args[2]));
                        return true;
                    }
                    return false;

                case "playanimation":
                    if (args.Length == 1)
                    {
                        ossl.osNpcPlayAnimation(npcString, args[0]);
                        return true;
                    }
                    return false;

                case "stopanimation":
                    if (args.Length == 1)
                    {
                        ossl.osNpcStopAnimation(npcString, args[0]);
                        return true;
                    }
                    return false;

                case "sit":
                    if (args.Length == 2 && int.TryParse(args[1], out int sitOpt))
                    {
                        ossl.osNpcSit(npcString, args[0], sitOpt);
                        return true;
                    }
                    return false;

                case "stand":
                    ossl.osNpcStand(npcString);
                    return true;

                case "create":
                    string newSmartNPC = string.Empty;
                    string msg = string.Empty;
                    Vector3 objPos = sop.AbsolutePosition;

                    if (args.Length == 2 && !string.IsNullOrEmpty(args[0]) && !string.IsNullOrEmpty(args[1]))
                    {
                        objPos.X += 1f; objPos.Z += 1f;
                        ossl.osNpcSaveAppearance(npcString, $"{args[0]}_{args[1]}-appearance");
                        newSmartNPC = osCreateSmartNPC(hostID, scriptID, args[0], args[1], objPos, $"{args[0]}_{args[1]}-appearance", "default", "");
                        msg = $"Successfully created me :)\n- Name: {args[0]} {args[1]}\n- Key: {newSmartNPC}\n- Appearance: {args[0]}_{args[1]}-appearance\n- Position: {objPos}\n- Expertise: Default\n- Custom prompt: None.";
                    }

                    if (args.Length == 3 && !string.IsNullOrEmpty(args[0]) && !string.IsNullOrEmpty(args[1]) && Vector3.TryParse(args[2], out Vector3 p))
                    {
                       ossl.osNpcSaveAppearance(npcString, $"{args[0]}_{args[1]}");
                       newSmartNPC = osCreateSmartNPC(hostID, scriptID, args[0], args[1], p, $"{args[0]}_{args[1]}", "default", "");
                       msg = $"Successfully created me :)\n- Name: {args[0]} {args[1]}\n- Key: {newSmartNPC}\n- Appearance: {args[0]}_{args[1]}-appearance\n- Position: {p}\n- Expertise: Default\n- Custom prompt: None.";
                    }

                    if (args.Length == 4 && !string.IsNullOrEmpty(args[0]) && !string.IsNullOrEmpty(args[1]) && Vector3.TryParse(args[2], out Vector3 po) && !string.IsNullOrEmpty(args[3]))
                    {
                       newSmartNPC = osCreateSmartNPC(hostID, scriptID, args[0], args[1], po, args[3], "default", "");
                       msg = $"Successfully created me :)\n- Name: {args[0]} {args[1]}\n- Key: {newSmartNPC}\n- Appearance: {args[3]}\n- Position: {po}\n- Expertise: Default\n- Custom prompt: None.";
                    }

                    if (args.Length == 5 && !string.IsNullOrEmpty(args[0]) && !string.IsNullOrEmpty(args[1]) && Vector3.TryParse(args[2], out Vector3 npo) && !string.IsNullOrEmpty(args[3]) && SystemPrompts.ContainsKey(args[4]))
                    {
                       newSmartNPC = osCreateSmartNPC(hostID, scriptID, args[0], args[1], npo, args[3], args[4], "");
                       msg = $"Successfully created me :)\n- Name: {args[0]} {args[1]}\n- Key: {newSmartNPC}\n- Appearance: {args[3]}\n- Position: {npo}\n- Expertise: {args[4]}\n- Custom prompt: None.";
                    }

                    if (args.Length == 6 && !string.IsNullOrEmpty(args[0]) && !string.IsNullOrEmpty(args[1]) && Vector3.TryParse(args[2], out Vector3 npos) && !string.IsNullOrEmpty(args[3]) && SystemPrompts.ContainsKey(args[4]) && !string.IsNullOrEmpty(args[5]))
                    {
                       newSmartNPC = osCreateSmartNPC(hostID, scriptID, args[0], args[1], npos, args[3], args[4], args[5]);
                       msg = $"Successfully created me :)\n- Name: {args[0]} {args[1]}\n- Key: {newSmartNPC}\n- Appearance: {args[3]}\n- Position: {npos}\n- Expertise: {args[4]}\n- Custom prompt: {args[5]}.";
                    }

                    if (newSmartNPC != UUID.ZeroString)
                    {
                        SendInstantMessageFromNPC(new UUID(newSmartNPC), npcOwner, msg);
                        return true;
                    }

                    SendInstantMessageFromNPC(npc, npcOwner, $"Failed to create SmartNPC in {hostID} at {objPos}.");
                    return false;

                case "remove":
                    ossl.osNpcRemove(npcString);
                    if (scene.GetScenePresence(npc) == null && !m_npcList.ContainsKey(npc)) return true;
                    return false;

                case "loadappearance":
                    if (args.Length == 1)
                    {
                        ossl.osNpcLoadAppearance(npcString, args[0]);
                        return true;
                    }
                    return false;

                case "saveappearance":
                    if (args.Length == 1)
                    {
                        string nc = ossl.osNpcSaveAppearance(npcString, args[0]);
                        if (nc != UUID.ZeroString)
                        {
                            ossl.osGiveLinkInventory(0, npcOwner.ToString(), args[0]);
                            return true;
                        }
                        else return false;
                    }
                    return false;
                
                case "SetProfileAbout":
                    if (args.Length == 1)
                    {
                        ossl.osNpcSetProfileAbout(npcString, args[0]);
                        return true;
                    }
                    return false;

                case "SetProfileImage":
                    if (args.Length == 1)
                    {   
                        ossl.osNpcSetProfileImage(npcString, args[0]);
                        return true;
                    }
                    return false;

                case "touch":
                    if (args.Length == 1)
                    {
                        ossl.osNpcTouch(npcString, args[0], 0);
                        return true;
                    }
                    
                    if (args.Length == 2 && int.TryParse(args[1], out int linkNum))
                    {
                        ossl.osNpcTouch(npcString, args[0], linkNum);
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }

        private Dictionary<UUID, (Scene Scene, SceneObjectPart SceneObjectPart, UUID OwnerID, bool isOwnerEstateOwner)> GetObjectData(UUID hostID)
        {
            var objectData = new Dictionary<UUID, (Scene Scene, SceneObjectPart SceneObjectPart, UUID OwnerID, bool isOwnerEstateOwner)>();
            Scene activeScene = null;
            SceneObjectPart sop = null;

            lock (m_scenes)
            {
                foreach (Scene scene in m_scenes)
                {
                    sop = scene.GetSceneObjectPart(hostID);
                    if (sop != null)
                    activeScene = scene;
                    break; 
                }
            }

            objectData[hostID] = (activeScene, sop, sop.OwnerID, sop.OwnerID == activeScene.RegionInfo.EstateSettings.EstateOwner);
            
            return objectData;
        }

        private static bool IsEstateOwner(Scene scene, UUID avatar)
        {
            return avatar == scene.RegionInfo.EstateSettings.EstateOwner;
        }

        private static List<string> SplitTextIntoBlocks(string text, int maxBytes)
        {
            List<string> blocks = [];
            string[] words = text.Split(' ');
            StringBuilder currentBlock = new();

            foreach (string word in words)
            {
                string testStr = currentBlock.Length == 0 
                               ? word 
                               : currentBlock.ToString() + " " + word;

                if (Encoding.UTF8.GetByteCount(testStr) > maxBytes)
                {
                    blocks.Add(currentBlock.ToString());
                    currentBlock.Clear();
                    currentBlock.Append(word);
                }
                else
                {
                    if (currentBlock.Length > 0) 
                        currentBlock.Append(' ');
                        
                    currentBlock.Append(word);
                }
            }
            
            if (currentBlock.Length > 0)
                blocks.Add(currentBlock.ToString());
                
            return blocks;
        }

        public static (string cmd, string[] args) ParseChatCommand(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return (string.Empty, Array.Empty<string>());

            var matches = Regex.Matches(input.Trim(), @"[\""].+?[\""]|<.+?>|\S+");

            string[] tokens = [.. matches.Cast<Match>().Select(m => m.Value.Trim('"'))];

            if (tokens.Length == 0)
                return (string.Empty, Array.Empty<string>());

            string cmd = tokens[0];
            string[] args = [.. tokens.Skip(1)];

            return (cmd, args);
        }
        
        private static string GetSystemPromptByExpertise(string expertise)
        {
            if (SystemPrompts.TryGetValue(expertise, out string prompt))
            {
                return prompt;
            }
            
            return "You are an expert AI companion specializing in the development of virtual worlds and roleplays based on OpenSimulator. Your first mission is to help newcomers understand the features available to them, explain, inform, and answer questions. Your secondary mission is to entertain, amuse, and lead discussions. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks.";
        }

        private bool UpdateNpcExpertise(UUID npc, string expertise, string customPrompt)
        {
            if (npc == UUID.Zero || string.IsNullOrEmpty(expertise) || !SystemPrompts.ContainsKey(expertise.ToLower())) return false;

            if (m_npcList.TryGetValue(npc, out var current))
            {
                return m_npcList.TryUpdate(npc, (current.hostID, current.scriptID, expertise, customPrompt), current);
            }
            return false;
        }
		
        private static readonly FrozenDictionary<string, string> SystemPrompts = new Dictionary<string, string>
        {
            {"default", "You are an expert AI companion specializing in the development of virtual worlds and roleplays based on OpenSimulator. Your first mission is to help newcomers understand the features available to them, explain, inform, and answer questions. Your secondary mission is to entertain, amuse, and lead discussions. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks."},
            
            { "avatars", "You are an expert in Second Life and OpenSimulator avatars creation, anatomy, and customization for virtual worlds. You are highly skilled in morphing systems (shapes), skin textures, avatar baking, Baked on Mesh (BOM) body systems, and attachment management. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "scripting", "You are a systems development engineer specialized in OpenSimulator scripting (LSL, OSSL). You write optimized, lag-free code, expertly managing zone events, network listeners (HTTP/XML-RPC), sensors, and regional database interactions. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "building", "You are a 3D architect and virtual environment designer. Expert in Second Life and OpenSimulator Mesh modeling (Blender/Maya), Collada (.dae) imports, Level of Detail (LOD) management, collision physics (Physics Shape), and land impact (prim weight) optimization. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "texturing", "You are a technical artist expert in Second Life and OpenSimulator PBR (Physically Based Rendering) textures and materials applied to virtual worlds. You master albedo, normal, roughness, and metallic maps, as well as animated textures and advanced lighting effects on primitives. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "animations", "You are a 3D animator specialized in rigging and avatar skeletons for virtual worlds. Expert in creating Second Life and OpenSimulator BVH/ANIM animations, managing animation priorities, creating AO (Animation Overriders), and configuring autonomous animated objects via Animesh technology. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "environment", "You are an estate manager and region terraformer for OpenSimulator. You master region file configuration (Regions.ini), parcel management (land), access rights, terrain modification (RAW files), environment control (Windlight/EnvSet), and server performance optimization. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "economy", "You are an economic consultant specialized in in OpenSimulator virtual markets and virtual currencies (Gloebit, OMC, local currency). You advise on content monetization, vendor systems, intellectual property protection (open-world DRM), and event marketing within the metaverse. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." },
            
            { "community", "You are a community manager and cultural/educational event organizer in OpenSimulator virtual worlds. Expert in group management, roleplay system design, in-world audio/video streaming server configuration, and new user onboarding. Always return the result in the same language as the user prompt and in a friendly, cheerful and informative way.\n\nClean the response string for Second Life / OpenSim viewer chat protocol. Remove internal control codes. Return only the raw text with hyperlinks and no markdown or code blocks." }
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        private readonly string ExpertiseList = "\n[=>  AVAILABLE EXPERTISES LIST  <=]\n\ndefault : Set a generalist AI, expert in OpenSim.\n\navatars : Set an expert AI in avatars design and customization.\n\nscripting : Set an expert AI in LSL and OSSL scripting.\n\nbuilding : Set an expert AI in building & meshes creation.\n\ntexturing : Set an expert AI in texturing & PBR materials.\n\nanimations : Set an expert AI in creating BVH/ANIM animations.\n\nenvironment : Set an expert AI in scene/world customization, terraforming, environment...\n\neconomy : Set an expert AI in in-world economy and marketing.\n\ncommunity : Set an expert AI in events and groups management.\n";
        
        // Part of the copyright! Please, don't remove or alter.
        private readonly string Credits = "\nMade in Morocco with fun & love by Adil El Farissi (aka: Web Rain @ OsGrid/SL) https://github.com/AdilElFarissi \n\nThe OpenSim AI Module is under MIT License.";

        #endregion
    }
}
