using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Eitan.Sherpa.Onnx.Unity.Mono.Components;
using Eitan.Sherpa.Onnx.Unity.Mono.Inputs;
using Eitan.SherpaONNXUnity.Runtime;
using UnityEngine;

namespace ChatdollKit.SpeechListener 
{
    public class RealtimeSpeechListener : MonoBehaviour, ISpeechListener
    {
        public bool _IsEnabled = true;
        public virtual bool IsEnabled
        {
            get
            {
                return _IsEnabled;
            }
            set
            {
                _IsEnabled = value;
            }
        }

        // Recognizer
        public Func<string, UniTask> OnRecognized { get; set; }
        public Action OnBargeIn { get; set; }
        public Func<string, float, bool> BargeInCondition { get; set; }
        public Action<string> OnPartialRecognized { get; set; }
        public Action OnVoiced { get; set; }
        public bool IsRecording { get; private set; }
        public bool IsVoiceDetected { get; private set; }

        [Header("Sherpa Components")]
        [SerializeField] private SpeechRecognizerComponent recognizer;
        [SerializeField] private SherpaMicrophoneInput microphone;

        [Header("Voice Activity (optional)")]
        [SerializeField]
        [Tooltip("Silero (or other) VAD on the same mic stream. When a speech segment closes, we finalize using the recognizer's latest transcript.")]
        private VoiceActivityDetectionComponent voiceActivity;

        [SerializeField]
        [Tooltip("When assigned and VAD model is ready, SpeechSegmentReady ends the utterance instead of waiting only on text debounce.")]
        private bool useVadSegmentForFinalization = true;

        [SerializeField]
        [Tooltip("Ignore VAD segments shorter than this (seconds) to reduce click/noise false finals.")]
        private float vadMinimumSegmentSeconds = 0.12f;

        [Header("Barge-in Settings")]
        public int BargeInMinTextLength = 2;
        [SerializeField] private float EndOfSpeechSilenceSeconds = 1.2f;

        private bool bargeInTriggered = false;
        private bool vadModelReady;
        private string lastTranscript = string.Empty;
        private string lastRecognizedTranscript = string.Empty;
        private CancellationTokenSource recognizeDebounceCts;

        private bool modelReady = false;
        private int characterSpeechCaptureSuspendDepth;

        /// <summary>
        /// Stops Sherpa microphone capture while the character speaks so speaker output is not fed back into streaming ASR.
        /// Pair with <see cref="NotifyCharacterSpeechEnded"/> (reference-counted for sequential voices).
        /// </summary>
        public void NotifyCharacterSpeechStarted()
        {
            if (microphone == null)
            {
                return;
            }

            if (characterSpeechCaptureSuspendDepth++ == 0)
            {
                microphone.StopCapture();
            }
        }

        /// <summary>
        /// Resumes microphone capture after a character speech segment when the suspend depth returns to zero.
        /// </summary>
        public void NotifyCharacterSpeechEnded()
        {
            if (microphone == null)
            {
                return;
            }

            characterSpeechCaptureSuspendDepth = Mathf.Max(0, characterSpeechCaptureSuspendDepth - 1);
            if (characterSpeechCaptureSuspendDepth == 0)
            {
                microphone.TryStartCapture();
            }
        }
        private static readonly HashSet<string> FillerWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "um", "uh", "er", "ah", "hmm", "emm", "mmm",
            "额", "呃", "嗯", "啊", "哦", "唉", "诶", "欸"
        };

        private static readonly HashSet<string> ShortCompleteUtterances = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ok", "okay", "yes", "no", "sure", "hi", "hello", "thanks", "thank you",
            "好的", "可以", "行", "是", "不是", "对", "不对", "好", "你好", "谢谢", "在吗"
        };

        private static readonly string[] EnglishVerbHints =
        {
            "am", "is", "are", "was", "were", "be", "can", "could", "do", "did", "does",
            "have", "has", "had", "want", "need", "say", "tell", "hear", "help", "give",
            "make", "go", "come", "ask", "know", "think", "please"
        };

        private static readonly char[] TerminalPunctuations = { '.', '!', '?', '。', '！', '？', '…' };
        private static readonly char[] TokenSeparators = { ' ', '\t', '\r', '\n', ',', '.', '!', '?', '，', '。', '！', '？', '、' };

        public void ChangeSessionConfig(float silenceDurationThreshold = float.MinValue, float minRecordingDuration = float.MinValue, float maxRecordingDuration = float.MinValue)
        {
            Debug.LogWarning("Session configuration for RealtimeSpeechListener is managed on the Sherpa side.");
        }

        public void StartListening(bool stopBeforeStart = false)
        {
            if (recognizer != null)
            {
                ResetRecognitionState();
                recognizer.TranscriptionReadyEvent.AddListener(HandleTranscriptReady);
            }

            if (voiceActivity != null && useVadSegmentForFinalization)
            {
                voiceActivity.SpeechSegmentReady += HandleVadSpeechSegmentReady;
                voiceActivity.SpeakingStateChanged += HandleVadSpeakingStateChanged;
            }
        }

        public void StopListening()
        {
            if (recognizer != null)
            {
                recognizer.TranscriptionReadyEvent.RemoveListener(HandleTranscriptReady);
            }

            if (voiceActivity != null)
            {
                voiceActivity.SpeechSegmentReady -= HandleVadSpeechSegmentReady;
                voiceActivity.SpeakingStateChanged -= HandleVadSpeakingStateChanged;
            }

            recognizeDebounceCts?.Cancel();
            recognizeDebounceCts?.Dispose();
            recognizeDebounceCts = null;
        }

        private void HandleRecognizerReadyState(bool ready)
        {
            modelReady = ready;
            if (ready)
            {
                Debug.Log($"🎤 RealtimeSpeechListener: Model {recognizer.ModelId} is ready.");
                StartListening();
            }
            else
            {
                Debug.LogError("🎤 RealtimeSpeechListener: Model is not ready.");
            }
        }

        private void HandleTranscriptReady(string transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return;
            }

            transcript = transcript.Trim();
            if (string.Equals(lastTranscript, transcript, StringComparison.Ordinal))
            {
                return;
            }
            lastTranscript = transcript;

            // 实时更新识别结果 / Update transcript in real time
            
            OnPartialRecognized?.Invoke(transcript);

            if (!bargeInTriggered)
            {
                var shouldBargeIn = BargeInCondition != null
                    ? BargeInCondition(transcript, 0f)
                    : ShouldTriggerBargeIn(transcript);

                if (shouldBargeIn)
                {
                    bargeInTriggered = true;
                    OnBargeIn?.Invoke();
                }
            }

            Debug.Log($"🎤 RealtimeSpeechListener: TranscriptReady: {transcript}");

            // Text debounce remains a fallback when VAD is absent, not ready, or misses a segment.
            ScheduleRecognizeDebounce(transcript);
        }

        private void HandleFeedbackMessage(string message)
        {
            Debug.Log($"🎤 RealtimeSpeechListener: FeedbackMessage: {message}");
        }

        private void HandleFeedback(SherpaFeedback feedback)
        {
            Debug.Log($"🎤 RealtimeSpeechListener: Feedback: {feedback.Message}, exception: {feedback.Exception}, metadata: {feedback.Metadata}");
        }

        private void HandleVadReadyStateChanged(bool ready)
        {
            vadModelReady = ready;
            if (ready)
            {
                Debug.Log($"🎤 RealtimeSpeechListener: VAD model ready ({voiceActivity.ModelId}).");
            }
        }

        private void HandleVadSpeakingStateChanged(bool speaking)
        {
            IsVoiceDetected = speaking;
            if (speaking)
            {
                OnVoiced?.Invoke();
            }
        }

        private void HandleVadSpeechSegmentReady(float[] samples, int sampleRate)
        {
            if (!useVadSegmentForFinalization || !vadModelReady)
            {
                return;
            }

            var duration = samples != null && sampleRate > 0 ? samples.Length / (float)sampleRate : 0f;
            if (duration < vadMinimumSegmentSeconds)
            {
                return;
            }

            recognizeDebounceCts?.Cancel();
            recognizeDebounceCts?.Dispose();
            recognizeDebounceCts = null;

            var text = (lastTranscript ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            Debug.Log($"🎤 RealtimeSpeechListener: VAD segment closed ({duration:F2}s) -> EmitRecognized: {text}");
            EmitRecognized(text);
        }

        // Start is called before the first frame update
        void Start()
        {
            if (recognizer == null){
                recognizer = GetComponent<SpeechRecognizerComponent>() ?? GameObject.FindObjectOfType<SpeechRecognizerComponent>();
            }

            if (microphone == null){
                microphone = GetComponent<SherpaMicrophoneInput>() ?? GameObject.FindObjectOfType<SherpaMicrophoneInput>();
            }

            if (voiceActivity == null)
            {
                voiceActivity = GetComponent<VoiceActivityDetectionComponent>() ?? GameObject.FindObjectOfType<VoiceActivityDetectionComponent>();
            }

            if (recognizer != null && microphone != null)
            {

                recognizer.InitializationStateChangedEvent.AddListener(HandleRecognizerReadyState);
                recognizer.FeedbackMessages.AddListener(HandleFeedbackMessage);
                recognizer.FeedbackReceived += HandleFeedback;
                recognizer.BindInput(microphone);
            }

            if (voiceActivity != null && microphone != null)
            {
                voiceActivity.InitializationStateChangedEvent.AddListener(HandleVadReadyStateChanged);
                voiceActivity.BindInput(microphone);
            }
        }

        // Update is called once per frame
        void Update()
        {
            
        }

        void OnDestroy()
        {
            recognizeDebounceCts?.Cancel();
            recognizeDebounceCts?.Dispose();
            recognizeDebounceCts = null;

            if (voiceActivity != null)
            {
                voiceActivity.SpeechSegmentReady -= HandleVadSpeechSegmentReady;
                voiceActivity.SpeakingStateChanged -= HandleVadSpeakingStateChanged;
                voiceActivity.InitializationStateChangedEvent.RemoveListener(HandleVadReadyStateChanged);
            }

            if (recognizer != null)
            {
                recognizer.TranscriptionReadyEvent.RemoveAllListeners();
                recognizer.InitializationStateChangedEvent.RemoveAllListeners();
                recognizer.FeedbackMessages.RemoveAllListeners();
                recognizer.FeedbackReceived -= HandleFeedback;
                recognizer.DisposeModule();
                modelReady = false;
            }
        }

        private bool ShouldTriggerBargeIn(string transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return false;
            }

            var normalized = transcript.Trim();
            if (FillerWords.Contains(normalized))
            {
                return false;
            }

            var pureLength = normalized.Replace(" ", string.Empty).Length;
            return pureLength >= BargeInMinTextLength;
        }

        private bool IsLikelyCompleteSentence(string transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return false;
            }

            var text = transcript.Trim();
            if (ShortCompleteUtterances.Contains(text))
            {
                return true;
            }

            if (text.Length <= 1)
            {
                return false;
            }

            // Debounce already requires stable text over EndOfSpeechSilenceSeconds; keep rules light so real utterances are not dropped.
            var hasTerminalPunctuation = TerminalPunctuations.Contains(text[text.Length - 1]);
            var tokens = text.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            var tokenCount = tokens.Length;
            var compactLen = text.Replace(" ", string.Empty).Replace("\t", string.Empty).Length;

            if (hasTerminalPunctuation && (tokenCount >= 2 || compactLen >= 2))
            {
                return true;
            }

            if (ContainsCjk(text) && compactLen >= 3)
            {
                return true;
            }

            if (tokenCount >= 2 && tokens.Any(t => EnglishVerbHints.Contains(t.ToLowerInvariant())))
            {
                return true;
            }

            if (tokenCount >= 2 && compactLen >= 6)
            {
                return true;
            }

            return tokenCount >= 4;
        }

        private static bool ContainsCjk(string text)
        {
            foreach (var c in text)
            {
                if (c >= 0x4E00 && c <= 0x9FFF)
                {
                    return true;
                }
            }
            return false;
        }

        private void ScheduleRecognizeDebounce(string transcriptSnapshot)
        {
            recognizeDebounceCts?.Cancel();
            recognizeDebounceCts?.Dispose();
            recognizeDebounceCts = new CancellationTokenSource();
            var token = recognizeDebounceCts.Token;
            DebounceRecognizeAsync(transcriptSnapshot, token).Forget();
        }

        private bool IsVadFinalizationActive()
        {
            return useVadSegmentForFinalization && voiceActivity != null && vadModelReady;
        }

        private async UniTaskVoid DebounceRecognizeAsync(string transcriptSnapshot, CancellationToken token)
        {
            try
            {
                await UniTask.Delay(TimeSpan.FromSeconds(EndOfSpeechSilenceSeconds), cancellationToken: token);

                if (token.IsCancellationRequested || transcriptSnapshot != lastTranscript)
                {
                    return;
                }

                if (IsVadFinalizationActive())
                {
                    // VAD already defines utterance boundaries; debounce is only a fallback: stable transcript, no sentence heuristics.
                    var trimmed = transcriptSnapshot.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        EmitRecognized(trimmed);
                    }
                }
                else if (IsLikelyCompleteSentence(transcriptSnapshot))
                {
                    EmitRecognized(transcriptSnapshot);
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore cancellation in debounce path.
            }
        }

        private void EmitRecognized(string transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return;
            }

            var normalized = transcript.Trim();
            if (string.Equals(normalized, lastRecognizedTranscript, StringComparison.Ordinal))
            {
                return;
            }
            Debug.Log($"🎤 RealtimeSpeechListener: EmitRecognized: {normalized}");
            lastRecognizedTranscript = normalized;
            OnRecognized?.Invoke(normalized).Forget();

            // Reset barge-in state for next utterance cycle.
            bargeInTriggered = false;
        }

        private void ResetRecognitionState()
        {
            bargeInTriggered = false;
            lastTranscript = string.Empty;
            lastRecognizedTranscript = string.Empty;
            recognizeDebounceCts?.Cancel();
            recognizeDebounceCts?.Dispose();
            recognizeDebounceCts = null;
        }
    }
}

