using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;

namespace ChatdollKit.LLM.Grok
{
    public class GrokService : LLMServiceBase
    {
        [Header("API configuration")]
        public string ApiKey;
        public string Model = "grok-3-mini";                    // grok-3 或 grok-3-mini
        public string ChatCompletionUrl;                   // 留空自動使用官方

        public int MaxTokens = 0;
        public float Temperature = 0.7f;
        public float FrequencyPenalty = 0.0f;
        public float PresencePenalty = 0.0f;
        public List<string> Stop;

        [Header("Network configuration")]
        [SerializeField]
        protected int responseTimeoutSec = 30;
        [SerializeField]
        protected float noDataResponseTimeoutSec = 5.0f;

        protected override void UpdateContext(LLMSession llmSession)
        {
            // === 修正點：使用 [Count-1] 取代 .Last() ===
            var lastUserMessage = llmSession.Contexts[llmSession.Contexts.Count - 1];

            if (lastUserMessage is GrokUserMessage grokUserMessage)
            {
                grokUserMessage.content.RemoveAll(part => !(part is TextContentPart));
            }
            context.Add(lastUserMessage);

            var assistantMessage = new GrokAssistantMessage();
            if (!string.IsNullOrEmpty(llmSession.StreamBuffer))
            {
                assistantMessage.content = llmSession.StreamBuffer;
            }
            if (!string.IsNullOrEmpty(((GrokSession)llmSession).ToolCallId))
            {
                assistantMessage.tool_calls = new List<Dictionary<string, object>>()
                {
                    new Dictionary<string, object>()
                    {
                        { "id", ((GrokSession)llmSession).ToolCallId },
                        { "type", "function" },
                        { "function", new Dictionary<string, string>() {
                            { "name", llmSession.FunctionName },
                            { "arguments", llmSession.StreamBuffer }
                        }},
                    }
                };
                llmSession.Contexts.Add(assistantMessage);
            }
            context.Add(assistantMessage);

            contextUpdatedAt = Time.time;
        }

#pragma warning disable CS1998
        public override async UniTask<List<ILLMMessage>> MakePromptAsync(string userId, string inputText, Dictionary<string, object> payloads, CancellationToken token = default)
        {
            var messages = new List<ILLMMessage>();

            if (!string.IsNullOrEmpty(SystemMessageContent))
            {
                messages.Add(new GrokSystemMessage(SystemMessageContent));
            }

            messages.AddRange(GetContext(historyTurns * 2));

            if (((Dictionary<string, object>)payloads["RequestPayloads"]).ContainsKey("imageBytes"))
            {
                var imageBytes = (byte[])((Dictionary<string, object>)payloads["RequestPayloads"])["imageBytes"];
                messages.Add(new GrokUserMessage(inputText, "data:image/jpeg;base64," + Convert.ToBase64String(imageBytes)));
            }
            else
            {
                messages.Add(new GrokUserMessage(inputText));
            }

            return messages;
        }
#pragma warning restore CS1998

        public override async UniTask<ILLMSession> GenerateContentAsync(List<ILLMMessage> messages, Dictionary<string, object> payloads, bool useFunctions = true, int retryCounter = 1, CancellationToken token = default)
        {
            var requestPayloads = (Dictionary<string, object>)payloads["RequestPayloads"];
            var customParameters = requestPayloads.ContainsKey(CustomParameterKey) ? (Dictionary<string, string>)requestPayloads[CustomParameterKey] : new Dictionary<string, string>();
            var customHeaders = requestPayloads.ContainsKey(CustomHeaderKey) ? (Dictionary<string, string>)requestPayloads[CustomHeaderKey] : new Dictionary<string, string>();

            var grokSession = new GrokSession();
            grokSession.Contexts = messages;
            grokSession.ContextId = contextId;
            grokSession.StreamingTask = StartStreamingAsync(grokSession, customParameters, customHeaders, useFunctions, token);

            await WaitForResponseType(grokSession, token);

            if (grokSession.ResponseType == ResponseType.Timeout)
            {
                if (retryCounter > 0)
                {
                    Debug.LogWarning($"Grok timeouts with no response data. Retrying ...");
                    grokSession = (GrokSession)await GenerateContentAsync(messages, payloads, useFunctions, retryCounter - 1, token);
                }
                else
                {
                    Debug.LogError($"Grok timeouts with no response data.");
                    grokSession.ResponseType = ResponseType.Error;
                    grokSession.StreamBuffer = ErrorMessageContent;
                }
            }

            return grokSession;
        }

        public virtual async UniTask StartStreamingAsync(GrokSession grokSession, Dictionary<string, string> customParameters, Dictionary<string, string> customHeaders, bool useFunctions = true, CancellationToken token = default)
        {
            grokSession.CurrentStreamBuffer = string.Empty;

            var data = new Dictionary<string, object>()
            {
                { "model", Model },
                { "temperature", Temperature },
                { "messages", grokSession.Contexts },
                { "stream", true },
            };

            if (MaxTokens > 0) data.Add("max_tokens", MaxTokens);
            if (FrequencyPenalty != 0) data["frequency_penalty"] = FrequencyPenalty;
            if (PresencePenalty != 0) data["presence_penalty"] = PresencePenalty;
            if (Stop != null && Stop.Count > 0) data.Add("stop", Stop);

            if (Tools.Count > 0)
            {
                var tools = new List<Dictionary<string, object>>();
                foreach (var tool in Tools)
                {
                    tools.Add(new Dictionary<string, object>() { { "type", "function" }, { "function", tool } });
                }
                data.Add("tools", tools);
                if (!useFunctions) data.Add("tool_choice", "none");
            }

            foreach (var p in customParameters) data[p.Key] = p.Value;

            using var streamRequest = new UnityWebRequest(
                string.IsNullOrEmpty(ChatCompletionUrl) ? "https://api.x.ai/v1/chat/completions" : ChatCompletionUrl,
                "POST"
            );

            streamRequest.timeout = responseTimeoutSec;
            streamRequest.SetRequestHeader("Authorization", "Bearer " + ApiKey);
            streamRequest.SetRequestHeader("Content-Type", "application/json");
            foreach (var h in customHeaders) streamRequest.SetRequestHeader(h.Key, h.Value);

            if (DebugMode) Debug.Log($"Request to Grok: {JsonConvert.SerializeObject(data)}");

            var bodyRaw = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data));
            streamRequest.uploadHandler = new UploadHandlerRaw(bodyRaw);

            var downloadHandler = new GrokStreamDownloadHandler();
            downloadHandler.DebugMode = DebugMode;
            downloadHandler.SetReceivedChunk = (chunk) =>
            {
                grokSession.ResponseType = ResponseType.Content;
                grokSession.CurrentStreamBuffer += chunk;
                grokSession.StreamBuffer += chunk;
            };
            downloadHandler.SetToolCallInfo = (id, name, arguments) =>
            {
                grokSession.ResponseType = ResponseType.Content;
                if (!string.IsNullOrEmpty(id)) grokSession.ToolCallId = id;
                if (!string.IsNullOrEmpty(name)) grokSession.FunctionName = name;
                if (!string.IsNullOrEmpty(arguments)) grokSession.FunctionArguments += arguments;
            };
            streamRequest.downloadHandler = downloadHandler;

            _ = streamRequest.SendWebRequest();

            var noDataResponseTimeoutsAt = DateTime.Now.AddMilliseconds(noDataResponseTimeoutSec * 1000);

            while (true)
            {
                if (streamRequest.result == UnityWebRequest.Result.Success) break;
                else if (streamRequest.downloadedBytes == 0 && DateTime.Now > noDataResponseTimeoutsAt)
                {
                    streamRequest.Abort();
                    grokSession.ResponseType = ResponseType.Timeout;
                    break;
                }
                else if (streamRequest.isDone)
                {
                    Debug.LogError($"Grok error: {streamRequest.error}");
                    grokSession.ResponseType = ResponseType.Error;
                    break;
                }
                else if (token.IsCancellationRequested)
                {
                    streamRequest.Abort();
                    grokSession.ResponseType = ResponseType.Error;
                    break;
                }
                await UniTask.Delay(10);
            }

            if (grokSession.ResponseType != ResponseType.Error && grokSession.ResponseType != ResponseType.Timeout)
            {
                UpdateContext(grokSession);
            }

            if (grokSession.ResponseType == ResponseType.Error)
            {
                throw new Exception($"Grok ends with error: {streamRequest.error}");
            }

            var extractedTags = ExtractTags(grokSession.CurrentStreamBuffer);
            if (extractedTags.Count > 0 && HandleExtractedTags != null)
            {
                HandleExtractedTags(extractedTags, grokSession);
            }

            if (!string.IsNullOrEmpty(grokSession.ToolCallId))
            {
                foreach (var tool in gameObject.GetComponents<ITool>())
                {
                    var toolSpec = tool.GetToolSpec();
                    if (toolSpec.name == grokSession.FunctionName)
                    {
                        var toolResponse = await tool.ExecuteAsync(grokSession.FunctionArguments, token);
                        grokSession.Contexts.Add(new GrokFunctionMessage(toolResponse.Body, grokSession.ToolCallId));

                        grokSession.ToolCallId = null;
                        grokSession.FunctionName = null;
                        grokSession.FunctionArguments = null;

                        await StartStreamingAsync(grokSession, customParameters, customHeaders, false, token);
                    }
                }
            }
            else
            {
                grokSession.IsResponseDone = true;
                if (DebugMode) Debug.Log($"Response from Grok: {JsonConvert.SerializeObject(grokSession.StreamBuffer)}");
            }
        }

        private async UniTask WaitForResponseType(GrokSession grokSession, CancellationToken token)
        {
            while (grokSession.ResponseType == ResponseType.None && !token.IsCancellationRequested)
            {
                await UniTask.Delay(10, cancellationToken: token);
            }
        }

        // ====================== Stream Handler ======================
        protected class GrokStreamDownloadHandler : DownloadHandlerScript
        {
            public Action<string> SetReceivedChunk;
            public Action<string, string, string> SetToolCallInfo;
            public bool DebugMode = false;

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || data.Length < 1) return false;

                var receivedData = System.Text.Encoding.UTF8.GetString(data, 0, dataLength);

                foreach (var d in receivedData.Split("data:"))
                {
                    if (string.IsNullOrEmpty(d) || d.Trim() == "[DONE]") continue;

                    GrokStreamResponse j;
                    try { j = JsonConvert.DeserializeObject<GrokStreamResponse>(d); }
                    catch { continue; }

                    if (j?.choices == null || j.choices.Count == 0) continue;

                    var delta = j.choices[0].delta;
                    if (delta == null) continue;

                    if (delta.tool_calls == null || delta.tool_calls.Count == 0)
                    {
                        SetReceivedChunk(delta.content);
                    }
                    else if (delta.tool_calls.Count > 0)
                    {
                        SetToolCallInfo(
                            delta.tool_calls[0].id,
                            delta.tool_calls[0].function.name,
                            delta.tool_calls[0].function.arguments
                        );
                    }
                }
                return true;
            }
        }

        // ====================== Session & Message Classes ======================
        public class GrokSession : LLMSession
        {
            public string ToolCallId { get; set; }
        }

        public class GrokStreamResponse
        {
            public List<StreamChoice> choices { get; set; }
        }

        public class StreamChoice
        {
            public Delta delta { get; set; }
        }

        public class Delta
        {
            public string content { get; set; }
            public List<ToolCall> tool_calls { get; set; }
        }

        public class ToolCall
        {
            public string id { get; set; }
            public FunctionCall function { get; set; }
        }

        public class FunctionCall
        {
            public string name { get; set; }
            public string arguments { get; set; }
        }

        public interface IContentPart
        {
            string type { get; }
        }

        public class TextContentPart : IContentPart
        {
            public string type { get; } = "text";
            public string text { get; set; }
            public TextContentPart(string text) => this.text = text;
        }

        public class ImageUrlContentPart : IContentPart
        {
            public string type { get; } = "image_url";
            public Dictionary<string, string> image_url { get; set; }
            public ImageUrlContentPart(string imageUrl)
            {
                image_url = new Dictionary<string, string> { { "url", imageUrl } };
            }
        }

        public class GrokSystemMessage : ILLMMessage
        {
            public string role { get; } = "system";
            public string content { get; set; }
            public GrokSystemMessage(string content = null) => this.content = content;
        }

        public class GrokUserMessage : ILLMMessage
        {
            public string role { get; } = "user";
            public List<IContentPart> content { get; set; }

            public GrokUserMessage(string text)
            {
                content = new List<IContentPart> { new TextContentPart(text) };
            }

            public GrokUserMessage(string text, string imageUrl)
            {
                content = new List<IContentPart>();
                if (!string.IsNullOrEmpty(text)) content.Add(new TextContentPart(text));
                if (!string.IsNullOrEmpty(imageUrl)) content.Add(new ImageUrlContentPart(imageUrl));
            }
        }

        public class GrokAssistantMessage : ILLMMessage
        {
            public string role { get; } = "assistant";
            public string content { get; set; }
            public List<Dictionary<string, object>> tool_calls { get; set; }
        }

        public class GrokFunctionMessage : ILLMMessage
        {
            public string role { get; } = "tool";
            public string content { get; set; }
            public string tool_call_id { get; set; }

            public GrokFunctionMessage(string content, string tool_call_id)
            {
                this.content = content;
                this.tool_call_id = tool_call_id;
            }
        }

        public class GrokFunction : LLMTool
        {
            public GrokFunction(string name, string description) : base(name, description)
            {
                this.name = name;
                this.description = description;
                parameters = new GrokFunctionParameters();
            }
        }

        public class GrokFunctionParameters : LLMToolParameters { }
    }
}