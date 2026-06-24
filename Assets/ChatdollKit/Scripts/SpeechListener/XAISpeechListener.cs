using System;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;
using Cysharp.Threading.Tasks;

namespace ChatdollKit.SpeechListener
{
    public class XAISpeechListener : SpeechListenerBase
    {
        [Header("xAI Grok STT Settings")]
        public string ApiKey;
        public string Model = "grok-3-stt";        // xAI 目前推薦模型（可換成 grok-3-stt 等）
        public string Prompt;
        public float Temperature = 0.0f;

        // xAI STT API 文檔：https://docs.x.ai/docs/api-reference/stt
        protected override async UniTask<string> ProcessTranscriptionAsync(float[] samples, int sampleRate, CancellationToken token)
        {
            if (string.IsNullOrEmpty(ApiKey) || string.IsNullOrEmpty(Model))
            {
                Debug.LogError("API Key and/or Model are missing for XAISpeechListener");
                return string.Empty;
            }

            var form = new WWWForm();
            form.AddField("model", Model);
            
            // 可選參數
            if (!string.IsNullOrEmpty(Language))
            {
                form.AddField("language", Language.Contains("-") ? Language.Split("-")[0] : Language);
            }
            form.AddField("response_format", "text");           // 返回純文字
            if (!string.IsNullOrEmpty(Prompt))
            {
                form.AddField("prompt", Prompt);
            }
            form.AddField("temperature", Temperature.ToString());

            // 音頻檔案（xAI 接受 wav 格式）
            form.AddBinaryData("file", SampleToPCM(samples, sampleRate, 1), "voice.wav");

            using (UnityWebRequest request = UnityWebRequest.Post("https://api.x.ai/v1/stt", form))
            {
                request.SetRequestHeader("Authorization", $"Bearer {ApiKey}");

                try
                {
                    await request.SendWebRequest().ToUniTask(cancellationToken: token);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Error at SendWebRequest() to xAI STT API: {ex.Message}\n{ex.StackTrace}");
                    throw;
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"xAI STT API Error: {request.error}\n{request.downloadHandler.text}");
                    throw new Exception(request.error);
                }

                return request.downloadHandler.text.Trim();
            }
        }
    }
}