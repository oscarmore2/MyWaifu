using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using Cysharp.Threading.Tasks;

namespace ChatdollKit.Model
{
    public class SpeechController : MonoBehaviour
    {
        public AudioSource AudioSource;
        public Func<string, Dictionary<string, object>, CancellationToken, UniTask<AudioClip>> SpeechSynthesizerFunc;
        public Action<Voice, CancellationToken> OnSayStart;
        public Action OnSayEnd;
        private ConcurrentQueue<Voice> voicePrefetchQueue = new ConcurrentQueue<Voice>();
        private CancellationTokenSource voicePrefetchCancellationTokenSource;
        public Action<float[]> HandlePlayingSamples;
        private ILipSyncHelper lipSyncHelper;

        [Header("uLipSync")]
        [SerializeField]
        [Tooltip("由 ModelController 在激活 Avatar 时调用 RefreshUlipSyncPlugin：在模型子级查找 uLipSync，并设置 HandlePlayingSamples → OnDataReceived（与 README WebGL 示例一致）。")]
        private bool allowAutoWireUlipSyncPlugin = true;
        [SerializeField]
        [Tooltip("打印旧链路（HandlePlayingSamples -> uLipSync）调试日志。")]
        private bool debugUlipSyncLegacyPipeline = true;

        private global::uLipSync.uLipSync ulipSyncPlugin;
        private Action<float[]> ulipSyncSampleBridge;
        private int ulipSyncFeedChannels = 1;
        private int ulipSyncChunkDebugBudget;

        private void Awake()
        {
            // LipSyncHelper
            lipSyncHelper = gameObject.GetComponent<ILipSyncHelper>();
        }

        private void Start()
        {
            StartVoicePrefetchTask().Forget();
        }

        private void OnDestroy()
        {
            TeardownUlipSyncPluginBridge();
            voicePrefetchCancellationTokenSource?.Cancel();
            voicePrefetchCancellationTokenSource?.Dispose();
        }

        /// <summary>
        /// 在 Avatar 子级或本物体（与 uLipSyncHelper.ConfigureViseme 一致）上查找 uLipSync，并挂上 TTS 采样桥接；传入 null 或 enable=false 时仅拆除本组件自动注册的桥接。
        /// </summary>
        public void RefreshUlipSyncPlugin(GameObject avatarRoot, bool enable)
        {
            TeardownUlipSyncPluginBridge();

            if (!enable || !allowAutoWireUlipSyncPlugin || avatarRoot == null)
            {
                return;
            }

            // ConfigureViseme 通常把 uLipSync 挂在 ModelController 与 SpeechController 同物体上；少数工程会挂在 Avatar 子级，故两处都查。
            ulipSyncPlugin = avatarRoot.GetComponentInChildren<global::uLipSync.uLipSync>(true)
                ?? gameObject.GetComponent<global::uLipSync.uLipSync>();
            if (ulipSyncPlugin == null)
            {
                if (debugUlipSyncLegacyPipeline)
                {
                    Debug.LogWarning("[SpeechController][uLipSync] RefreshUlipSyncPlugin: uLipSync component not found.");
                }
                return;
            }

            if (ulipSyncSampleBridge == null)
            {
                ulipSyncSampleBridge = FeedUlipSyncPluginFromTtsSamples;
            }

            HandlePlayingSamples = ulipSyncSampleBridge;

            if (debugUlipSyncLegacyPipeline)
            {
                var hasProfile = ulipSyncPlugin.profile != null;
                Debug.Log($"[SpeechController][uLipSync] Bridge attached. profile={hasProfile}, channels={ulipSyncFeedChannels}, allowAutoWire={allowAutoWireUlipSyncPlugin}");
            }
        }

        private void TeardownUlipSyncPluginBridge()
        {
            if (ulipSyncSampleBridge != null && HandlePlayingSamples == ulipSyncSampleBridge)
            {
                HandlePlayingSamples = null;
            }

            ulipSyncPlugin = null;
        }

        private void FeedUlipSyncPluginFromTtsSamples(float[] samples)
        {
            if (ulipSyncPlugin == null || samples == null || samples.Length == 0)
            {
                return;
            }

            // Say() 在 PlayOneShot 之前已整段拷贝到 pcmSnapshot，并在每块回调里传入新建的 float[]，此处无需再拷贝。
            ulipSyncPlugin.OnDataReceived(samples, ulipSyncFeedChannels);
        }

        private static float EstimateRms(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                return 0f;
            }

            double sum = 0d;
            for (int i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                sum += s * s;
            }

            return Mathf.Sqrt((float)(sum / samples.Length));
        }

        private int GetLipSyncChunkSize(int channels)
        {
            var safeChannels = Mathf.Max(1, channels);
            var target = safeChannels == 2 ? 2048 : 1024; // 与原参数一致，但保证按通道数对齐
            var aligned = (target / safeChannels) * safeChannels;
            return Mathf.Max(safeChannels, aligned);
        }

        public async UniTask Say(List<Voice> voices, CancellationToken token)
        {
            // Stop speech
            StopSpeech();
            PrefetchVoices(voices, token);

            // Speak sequentially
            foreach (var v in voices)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                OnSayStart?.Invoke(v, token);

                try
                {
                    // Download voice from web or TTS service
                    var downloadStartTime = Time.time;
                    AudioClip clip = null;

                    var parameters = v.TTSConfig != null ? v.TTSConfig.Params : new Dictionary<string, object>();
                    clip = await SpeechSynthesizerFunc(v.Text, parameters, token);

                    if (clip != null)
                    {
                        ulipSyncFeedChannels = Mathf.Max(1, clip.channels);
                        var channelCount = ulipSyncFeedChannels;
                        ulipSyncChunkDebugBudget = debugUlipSyncLegacyPipeline ? 3 : 0;

                        if (debugUlipSyncLegacyPipeline)
                        {
                            Debug.Log($"[SpeechController][uLipSync] Clip ready: name={clip.name}, len={clip.length:F3}s, freq={clip.frequency}, channels={channelCount}, hasBridge={(HandlePlayingSamples != null)}");
                        }

                        // Wait for PreGap remains after download
                        var preGap = v.PreGap - (Time.time - downloadStartTime);
                        if (preGap > 0)
                        {
                            if (!token.IsCancellationRequested)
                            {
                                try
                                {
                                    await UniTask.Delay((int)(preGap * 1000), cancellationToken: token);
                                }
                                catch (OperationCanceledException)
                                {
                                    // OperationCanceledException raises
                                    Debug.Log("Task canceled in waiting PreGap");
                                }
                            }
                        }

                        if (HandlePlayingSamples != null)
                        {
                            var totalSamples = clip.samples * channelCount;
                            if (totalSamples <= 0)
                            {
                                continue;
                            }

                            var pcmSnapshot = new float[totalSamples];
                            if (!clip.GetData(pcmSnapshot, 0))
                            {
                                Debug.LogWarning("Failed to get audio data from clip");
                            }
                            else
                            {
                                // 在播放前拷贝整段 PCM，口型与计时均只读 pcmSnapshot，不再与 AudioClip 数据别名或复用块缓冲。
                                var startTime = Time.realtimeSinceStartup;
                                var bufferSize = GetLipSyncChunkSize(channelCount);
                                var nextPosition = 0;

                                AudioSource.PlayOneShot(clip);

                                while (Time.realtimeSinceStartup - startTime < clip.length && !token.IsCancellationRequested)
                                {
                                    var elapsedTime = Time.realtimeSinceStartup - startTime;
                                    var currentPosition = Mathf.FloorToInt(elapsedTime * clip.frequency) * channelCount;
                                    currentPosition = Mathf.Min(currentPosition, pcmSnapshot.Length);

                                    while (nextPosition + bufferSize <= currentPosition &&
                                        nextPosition + bufferSize <= pcmSnapshot.Length)
                                    {
                                        var chunk = new float[bufferSize];
                                        Array.Copy(pcmSnapshot, nextPosition, chunk, 0, bufferSize);
                                        HandlePlayingSamples(chunk);
                                        if (ulipSyncChunkDebugBudget > 0)
                                        {
                                            ulipSyncChunkDebugBudget--;
                                            var rms = EstimateRms(chunk);
                                            Debug.Log($"[SpeechController][uLipSync] chunk sent: start={nextPosition}, size={bufferSize}, rms={rms:F5}");
                                        }
                                        nextPosition += bufferSize;
                                    }

                                    await UniTask.Delay(33, cancellationToken: token);  // 30FPS
                                }

                                if (nextPosition < pcmSnapshot.Length)
                                {
                                    var remaining = pcmSnapshot.Length - nextPosition;
                                    remaining = (remaining / channelCount) * channelCount;
                                    if (remaining <= 0)
                                    {
                                        continue;
                                    }

                                    var lastBuffer = new float[remaining];
                                    Array.Copy(pcmSnapshot, nextPosition, lastBuffer, 0, remaining);
                                    HandlePlayingSamples(lastBuffer);
                                    if (ulipSyncChunkDebugBudget > 0)
                                    {
                                        ulipSyncChunkDebugBudget--;
                                        var rms = EstimateRms(lastBuffer);
                                        Debug.Log($"[SpeechController][uLipSync] tail chunk sent: start={nextPosition}, size={remaining}, rms={rms:F5}");
                                    }
                                }
                            }
                        }
                        else
                        {
                            if (debugUlipSyncLegacyPipeline)
                            {
                                Debug.LogWarning("[SpeechController][uLipSync] HandlePlayingSamples is null. Legacy lip-sync bridge is not active.");
                            }
                            // PlayOneShot does not reliably drive AudioSource.isPlaying; wait by clip duration instead.
                            var playStartTime = Time.realtimeSinceStartup;
                            AudioSource.PlayOneShot(clip);
                            while (Time.realtimeSinceStartup - playStartTime < clip.length && !token.IsCancellationRequested)
                            {
                                await UniTask.Delay(33, cancellationToken: token);  // 30FPS
                            }
                        }

                        if (!token.IsCancellationRequested)
                        {
                            try
                            {
                                // Wait for PostGap
                                await UniTask.Delay((int)(v.PostGap * 1000), cancellationToken: token);
                            }
                            catch (OperationCanceledException)
                            {
                                Debug.Log("Task canceled in waiting PostGap");
                            }
                        }

                    }
                }

                catch (Exception ex)
                {
                    Debug.LogError($"Error at Say: {ex.Message}\n{ex.StackTrace}");
                }

                finally
                {
                    OnSayEnd?.Invoke();
                }
            }

            // Reset viseme
            lipSyncHelper?.ResetViseme();
        }

        // Start downloading voices from web/TTS
        public void PrefetchVoices(List<Voice> voices, CancellationToken token)
        {
            foreach (var voice in voices)
            {
                voicePrefetchQueue.Enqueue(voice);
            }
        }

        private async UniTaskVoid StartVoicePrefetchTask()
        {
            voicePrefetchCancellationTokenSource = new CancellationTokenSource();
            var token = voicePrefetchCancellationTokenSource.Token;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (voicePrefetchQueue.TryDequeue(out var voice))
                    {
                        var parameters = voice.TTSConfig != null ? voice.TTSConfig.Params : new Dictionary<string, object>();
                        await SpeechSynthesizerFunc(voice.Text, parameters, token);
                    }
                    else
                    {
                        await UniTask.Delay(10, cancellationToken: token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore OperationCanceledException
            }
        }

        // Stop speech
        public void StopSpeech()
        {
            AudioSource.Stop();
        }
    }
}
