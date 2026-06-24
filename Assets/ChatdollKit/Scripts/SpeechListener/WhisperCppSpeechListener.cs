using System.Threading;
using UnityEngine;
using Cysharp.Threading.Tasks;
using Whisper;
using Whisper.Utils;

namespace ChatdollKit.SpeechListener
{
    public class WhisperCppSpeechListener : SpeechListenerBase
    {
        private WhisperManager whisper;
        private MicrophoneRecord microphoneRecorder;

        private void Awake()
        {
            whisper = GetComponent<WhisperManager>() ?? FindObjectOfType<WhisperManager>();
            
            if (whisper == null)
            {
                Debug.LogError("❌ 找不到 WhisperManager！");
                return;
            }

            microphoneRecorder = GetComponent<MicrophoneRecord>() ?? FindObjectOfType<MicrophoneRecord>();

            if (microphoneRecorder == null)
            {
                Debug.LogError("❌ 找不到 MicrophoneRecord！");
                return;
            }

            microphoneRecorder.OnRecordStop += OnRecordStop;

            whisper.OnProgress += OnProgressHandler;
            whisper.OnNewSegment += OnNewSegment;

            microphoneRecorder.vadStop = true;

            Debug.Log("✅ WhisperCppSpeechListener 已就緒");

        }

        private void OnProgressHandler(int progress)
        {
            
        }

        private async void OnRecordStop(AudioChunk recordedAudio)
        {
            if (whisper == null || !whisper.IsLoaded)
            {
                Debug.LogWarning("Whisper 模型尚未載入完成");
                return;
            }

            if (!recordedAudio.IsVoiceDetected){
                Debug.Log("🎤 沒有語音，重新開始錄音");
                StartListening(true);
                return;
            }

            if (recordedAudio.Length < 0.1){
                Debug.Log("🎤 錄音時長太短，重新開始錄音");
                StartListening(true);
                return;
            }

            var res = await whisper.GetTextAsync(recordedAudio.Data, recordedAudio.Frequency, recordedAudio.Channels);
            if (res == null) 
                return;

           string text = res?.Result?.Trim() ?? "";

           Debug.Log($"🎤 Whisper 轉錄完成：{text}");
           if (string.IsNullOrEmpty(text) || text == "[BLANK_AUDIO]"){
                Debug.Log("🎤 轉錄結果為空，重新開始錄音");
                StartListening(true);
                return;
            }

            if (OnRecognized != null)
            {
                Debug.Log($"🎤 WhisperCppSpeechListener.OnRecordStop() 呼叫 OnRecognized: {text}");
                await OnRecognized(text);
                await UniTask.Delay(100);
                StartListening();
            } else {
                await UniTask.Delay(200);
                StartListening(true);
            }
            
        }

        public override void StartListening(bool stopBeforeStart = false){
            if (stopBeforeStart)
            {
                StopListening();
            }

            if (microphoneRecorder == null) return;

            Debug.Log("🎤 WhisperCppSpeechListener.StartListening() 開始錄音");
            microphoneRecorder.StartRecord();
        }

        // === 使用 WaitUntil 等待 MicrophoneManager 準備好 ===
        protected override void Start()
        {
            Debug.Log("🚀 WhisperCppSpeechListener.Start() 開始等待 MicrophoneManager...");

            // 等待直到 microphoneManager 不為 null
            // await UniTask.WaitUntil(() => base.microphoneManager != null);

            Debug.Log("✅ MicrophoneManager 已準備好，呼叫 base.Start()"); 
            StartListening();    // 讓父類執行 StartListening()
        }

        // protected override async UniTask<string> ProcessTranscriptionAsync(float[] samples, int sampleRate, CancellationToken token)
        // {
        //     if (whisper == null || !whisper.IsLoaded)
        //     {
        //         Debug.LogWarning("Whisper 模型尚未載入完成");
        //         return "";
        //     }

        //     var result = await whisper.GetTextAsync(samples, sampleRate, 1);

        //     string text = result?.Result?.Trim() ?? "";

        //     if (string.IsNullOrEmpty(text) || text == "[BLANK_AUDIO]")
        //         return "";

        //     Debug.Log($"🎤 Whisper 轉錄完成：{text}");
        //     return "";
        // }

        private void OnNewSegment(WhisperSegment segment)
        {
            Debug.Log($"[Whisper 即時] {segment.Text}");
        }

        private void OnDestroy()
        {
            if (whisper != null){
                whisper.OnNewSegment -= OnNewSegment;
                whisper.OnProgress -= OnProgressHandler;
            }
                
        }
    }
}