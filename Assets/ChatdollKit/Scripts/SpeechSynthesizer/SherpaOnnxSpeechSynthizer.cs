using System.Collections.Generic;
using UnityEngine;
using Eitan.Sherpa.Onnx.Unity.Mono.Components;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace ChatdollKit.SpeechSynthesizer
{
    public class SherpaOnnxSpeechSynthizer : SpeechSynthesizerBase
    {
        private static int requestIdSequence = 0;
        private static readonly SemaphoreSlim SherpaTtsGenerationLock = new SemaphoreSlim(1, 1);

        public bool _IsEnabled = true;
        public override bool IsEnabled
        {
            get { return _IsEnabled; }
            set { _IsEnabled = value; }
        }

        [SerializeField]
        private SpeechSynthesizerComponent synthesizer;
        [SerializeField] private int voiceId = 0;
        [SerializeField] private float speed = 1.0f;
        private bool modelReady;

        private void Awake()
        {
            if (synthesizer == null)
            {
                Debug.LogError("[SherpaOnnxSpeechSynthizer] SpeechSynthesizerComponent is not assigned.");
                return;
            }

            modelReady = false;
            synthesizer.InitializationStateChangedEvent.AddListener(HandleReadyState);
            synthesizer.SynthesisFailedEvent.AddListener(HandleSynthesisFailed);
        }

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var requestId = Interlocked.Increment(ref requestIdSequence);

            if (synthesizer == null)
            {
                Debug.LogError($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] SpeechSynthesizerComponent is not assigned.");
                return null;
            }

            if (!modelReady)
            {
                Debug.LogError($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] Model is not loaded.");
                return null;
            }


            if (string.IsNullOrWhiteSpace(text))
            {
                Debug.LogWarning($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] Cannot synthesize empty text.");
                return null;
            }

            if (isDebug)
            {
                Debug.Log($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] GenerateClipAsync start. voiceId={voiceId}, speed={speed}");
            }

            AudioClip clip;
            await SherpaTtsGenerationLock.WaitAsync(token);
            try
            {
                clip = await synthesizer.GenerateClipAsync(
                    text.Trim(),
                    voiceId,
                    speed,
                    token).ConfigureAwait(true);
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] GenerateClipAsync exception: {ex.Message}");
                throw;
            }
            finally
            {
                SherpaTtsGenerationLock.Release();
            }

            if (clip == null)
            {
                Debug.LogError($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] GenerateClipAsync returned null clip.");
            }
            else if (isDebug)
            {
                Debug.Log($"[SherpaOnnxSpeechSynthizer][Request:{requestId}] GenerateClipAsync success. clipLength={clip.length:F3}s");
            }

            return clip;
        }

        private void HandleReadyState(bool ready)
        {
            modelReady = ready;

            if (ready)
            {
                Debug.Log("[SherpaOnnxSpeechSynthizer] Model is loaded.");
            }
            else
            {
                Debug.LogError("[SherpaOnnxSpeechSynthizer] Model is not loaded.");
            }
        }

        private void HandleSynthesisFailed(string message)
        {
            Debug.LogError($"[SherpaOnnxSpeechSynthizer] Synthesis failed: {message}");
        }

        private void OnDestroy()
        {
            if (synthesizer != null)
            {
                synthesizer.InitializationStateChangedEvent.RemoveListener(HandleReadyState);
                synthesizer.SynthesisFailedEvent.RemoveListener(HandleSynthesisFailed);
                synthesizer.DisposeModule();
                modelReady = false;
            }
        }
    }
}
