using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>What the character is doing, for UI that shows state without text.</summary>
public enum ConversationState
{
    Idle,
    Listening,
    Thinking,
    Speaking,
    /// <summary>A short message for the user (too short, not heard, error). UI should revert to Idle after a moment.</summary>
    Notice
}

/// <summary>
/// Push-to-talk conversational character: mic -> speech-to-text -> LLM -> text-to-speech -> AudioSource.
/// Put uLipSync on the same GameObject so the mouth follows the AudioSource output.
/// Logs per-stage latency and total time to first audio.
/// With streaming on, the LLM reply is streamed and each sentence goes to TTS as soon as it is complete,
/// so speech starts on the first sentence while the rest is still being generated.
/// </summary>
[RequireComponent(typeof(AudioSource))]
public class ConversationalCharacter : MonoBehaviour
{
    private const int TtsSampleRate = 24000;

    [Header("API")]
    [Tooltip("Leave empty to use the OPENAI_API_KEY environment variable (editor only). Required for phone builds. Never commit or share a build with a key.")]
    [SerializeField] private string apiKeyOverride = "";
    [SerializeField] private string transcriptionModel = "gpt-4o-mini-transcribe";
    [SerializeField] private string chatModel = "gpt-4o-mini";
    [SerializeField] private string ttsModel = "gpt-4o-mini-tts";
    [SerializeField] private string voice = "nova";
    [Tooltip("How she should sound. Only works with gpt-4o-mini-tts. Leave empty to disable.")]
    [SerializeField, TextArea(2, 5)] private string voiceInstructions =
        "Warm, friendly and upbeat, like a welcoming guide. Natural conversational pace, slightly energetic, smiling while speaking.";
    [Tooltip("A request is aborted and retried only after this many seconds with no data moving. Slow but progressing downloads are never cut off.")]
    [SerializeField] private int requestTimeoutSeconds = 8;
    [SerializeField] private int maxAttempts = 3;

    [Header("Character")]
    [SerializeField, TextArea(3, 10)] private string systemPrompt =
        "You are a friendly guide at a games and media research lab. You speak out loud with a voice. " +
        "Answer in one or two short spoken sentences. No lists, no markdown.";
    [SerializeField] private int maxHistoryMessages = 10;

    [Header("Streaming")]
    [Tooltip("On: speak sentence by sentence while the LLM is still generating. Off: wait for the full reply (the baseline).")]
    [SerializeField] private bool useStreaming = true;
    [Tooltip("A sentence is only cut off once it has at least this many characters, to avoid tiny TTS calls.")]
    [SerializeField] private int minSentenceChars = 20;
    [Tooltip("Also cut the very first chunk at a comma, so she starts speaking on a short phrase.")]
    [SerializeField] private bool splitFirstChunkOnComma = true;
    [Tooltip("Later chunks may also split at a comma once they pass this length, so the next chunk's speech is ready before the current one ends. 0 disables.")]
    [SerializeField] private int maxChunkCharsBeforeComma = 70;

    [Header("Recording")]
    [Tooltip("Save each full reply as a WAV file, e.g. to feed MetaHuman Animator. The path is logged in the Console.")]
    [SerializeField] private bool saveRepliesAsWav = false;

    [Header("Barge-in")]
    [Tooltip("Pressing talk while she is thinking or speaking cuts her off and starts listening.")]
    [SerializeField] private bool allowBargeIn = true;

    [Header("Recording")]
    [Tooltip("Part of the mic name, e.g. \"Headset\" or \"Buds\". Empty uses the Windows default. Check the Console for the device list.")]
    [SerializeField] private string microphoneNameContains = "";
    [SerializeField] private int recordSampleRate = 16000;
    [SerializeField] private int maxRecordSeconds = 15;
    [SerializeField] private float minRecordSeconds = 0.3f;

    [Header("Tools")]
    [Tooltip("Lets the model call get_weather(city) via Open-Meteo.")]
    [SerializeField] private bool enableWeatherTool = true;

    [Header("Optional")]
    [SerializeField] private KnowledgeBase knowledgeBase;
    [SerializeField] private Animator animator;
    [SerializeField] private string thinkingBoolName = "IsThinking";

    /// <summary>Short status line for UI: idle, listening, thinking, speaking, errors.</summary>
    public event Action<string> StatusChanged;
    /// <summary>What the user said (transcript).</summary>
    public event Action<string> UserSaid;
    /// <summary>The character's reply, raised right as the audio starts.</summary>
    public event Action<string> CharacterSaid;
    /// <summary>Per-stage latency summary.</summary>
    public event Action<string> LatencyMeasured;
    /// <summary>True while waiting on STT/LLM/TTS, false once she starts speaking or the turn ends.</summary>
    public event Action<bool> ThinkingChanged;
    /// <summary>Raised together with StatusChanged, before it.</summary>
    public event Action<ConversationState> StateChanged;

    public ConversationState State { get; private set; } = ConversationState.Idle;

    private bool isThinking;

    private readonly List<ChatMessage> history = new();
    private readonly List<ChatTool> tools = new();
    private AudioSource audioSource;
    private OpenAIService service;
    private AudioClip recording;
    private string microphoneDevice;
    private bool isRecording;
    private bool isBusy;

    // Barge-in: each turn gets its own cancellation, so a new press can cancel just the running turn.
    private CancellationTokenSource turnCts;
    private int turnId;
    private string spokenThisTurn = "";
    private readonly List<float> replySamples = new();
    private int replySampleRate;

    private void Awake()
    {
        audioSource = GetComponent<AudioSource>();

        string apiKey = string.IsNullOrWhiteSpace(apiKeyOverride)
            ? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            : apiKeyOverride;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Debug.LogError("[Character] No API key. Set OPENAI_API_KEY and restart Unity Hub and the editor, or fill apiKeyOverride.");
            enabled = false;
            return;
        }

        service = new OpenAIService(apiKey)
        {
            TimeoutSeconds = requestTimeoutSeconds,
            MaxAttempts = maxAttempts
        };

        if (enableWeatherTool)
            tools.Add(new WeatherService().CreateTool());

        if (knowledgeBase != null)
            knowledgeBase.Initialize(service);

        microphoneDevice = ResolveMicrophone();
    }

    private void Start()
    {
        RequestMicrophonePermission();

        // Raised in Start so subscribers that hook up in OnEnable/Awake receive it.
        SetStatus(ConversationState.Idle, "Hold to talk");
    }

    /// <summary>Starts recording. Called by the Space key or the on-screen HoldToTalkButton.</summary>
    public void BeginTalk()
    {
        if (!enabled || isRecording)
            return;

        if (isBusy)
        {
            if (!allowBargeIn)
                return;

            Interrupt();
        }

        if (!HasMicrophonePermission())
        {
            RequestMicrophonePermission();
            SetStatus(ConversationState.Notice, "Allow the microphone");
            return;
        }

        StartRecording();
    }

    /// <summary>Stops recording and sends it. Called by the Space key or the on-screen HoldToTalkButton.</summary>
    public void EndTalk()
    {
        if (!isRecording)
            return;

        StopAndProcessAsync().Forget();
    }

    /// <summary>Cancels the running turn (any pending STT, LLM or TTS request and the playback queue) and goes quiet.</summary>
    private void Interrupt()
    {
        turnCts?.Cancel();

        if (audioSource.isPlaying)
            audioSource.Stop();

        isBusy = false;
        SetThinking(false);
        Debug.Log("[Character] Interrupted by the user.");
    }

    private static bool HasMicrophonePermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        return Permission.HasUserAuthorizedPermission(Permission.Microphone);
#else
        return true;
#endif
    }

    private static void RequestMicrophonePermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
            Permission.RequestUserPermission(Permission.Microphone);
#endif
    }

    private string ResolveMicrophone()
    {
        string[] devices = Microphone.devices;
        if (devices.Length == 0)
        {
            Debug.LogError("[Mic] No microphone found.");
            return null;
        }

        Debug.Log($"[Mic] Devices: {string.Join(" | ", devices)}");

        if (!string.IsNullOrWhiteSpace(microphoneNameContains))
        {
            foreach (string device in devices)
                if (device.IndexOf(microphoneNameContains, StringComparison.OrdinalIgnoreCase) >= 0) return Log(device);

            Debug.LogWarning($"[Mic] No device contains \"{microphoneNameContains}\", falling back to default.");
        }

        return Log(null);

        static string Log(string device)
        {
            Debug.Log($"[Mic] Using: {device ?? "Windows default"}");
            return device;
        }
    }

    private void Update()
    {
        // The sequential path returns before the clip ends, so drop back to Idle once she stops talking.
        if (State == ConversationState.Speaking && !isBusy && !audioSource.isPlaying)
            SetStatus(ConversationState.Idle, "Hold to talk");

        if (TalkKeyDown())
            BeginTalk();
        else if (TalkKeyUp())
            EndTalk();
    }

    private void StartRecording()
    {
        if (audioSource.isPlaying)
            audioSource.Stop();

        recording = Microphone.Start(microphoneDevice, false, maxRecordSeconds, recordSampleRate);
        isRecording = true;
        Debug.Log("[Character] Recording... release Space to send.");
        SetStatus(ConversationState.Listening, "Listening...");
    }

    private async UniTaskVoid StopAndProcessAsync()
    {
        isRecording = false;

        // GetPosition must be read before End, otherwise it returns 0.
        int position = Microphone.GetPosition(microphoneDevice);
        Microphone.End(microphoneDevice);

        if (position <= 0)
            position = recording.samples; // hit maxRecordSeconds

        if (position < recordSampleRate * minRecordSeconds)
        {
            Debug.Log("[Character] Recording too short, ignored.");
            SetStatus(ConversationState.Notice, "Too short");
            Destroy(recording);
            return;
        }

        float[] samples = new float[position * recording.channels];
        recording.GetData(samples, 0);
        Debug.Log($"[Mic] Peak level: {Mathf.Max(Mathf.Abs(Mathf.Min(samples)), Mathf.Max(samples)):0.000} (near 0 = silence)");
        byte[] wav = WavUtility.FromSamples(samples, recordSampleRate, recording.channels);
        Destroy(recording);

        isBusy = true;
        SetThinking(true);
        SetStatus(ConversationState.Thinking, "Thinking...");

        // Linked to OnDestroy, so quitting still cancels everything.
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        turnCts = cts;
        CancellationToken ct = cts.Token;
        int thisTurn = ++turnId;
        spokenThisTurn = "";
        replySamples.Clear();
        bool userMessageAdded = false;
        Stopwatch total = Stopwatch.StartNew();
        Stopwatch stage = Stopwatch.StartNew();

        try
        {
            // 1. Speech-to-text
            (string transcript, int sttTries) = await service.TranscribeAsync(wav, transcriptionModel, ct);
            long sttMs = stage.ElapsedMilliseconds;
            stage.Restart();

            if (string.IsNullOrWhiteSpace(transcript))
            {
                Debug.Log("[Character] Empty transcript.");
                SetStatus(ConversationState.Notice, "Didn't catch that");
                return;
            }

            UserSaid?.Invoke(transcript);

            // 2. LLM (includes optional retrieval)
            history.Add(new ChatMessage("user", transcript));
            TrimHistory();
            userMessageAdded = true;
            (List<ChatMessage> messages, int factsUsed, string retrievalInfo) = await BuildMessagesAsync(transcript, ct);

            string reply;
            string latency;

            if (useStreaming)
            {
                (reply, latency) = await RespondStreamingAsync(messages, total, ct);
                latency = $"[STREAM] STT {sttMs} ms{Tries(sttTries)} | {latency} | facts {factsUsed} ({retrievalInfo})";
            }
            else
            {
                (reply, latency) = await RespondSequentialAsync(messages, total, stage, ct);
                latency = $"[SEQUENTIAL] STT {sttMs} ms{Tries(sttTries)} | {latency} | facts {factsUsed} ({retrievalInfo})";
            }

            history.Add(new ChatMessage("assistant", reply));
            TrimHistory();

            LatencyMeasured?.Invoke(latency);
            Debug.Log($"[Latency] {latency}\nYou: {transcript}\nCharacter: {reply}");

            if (saveRepliesAsWav)
                SaveReplyWav();
        }
        catch (OperationCanceledException)
        {
            RememberInterruptedReply(userMessageAdded);
        }
        catch (Exception e)
        {
            // An aborted request can surface as a plain error; after a barge-in that's expected, not a failure.
            if (ct.IsCancellationRequested)
            {
                RememberInterruptedReply(userMessageAdded);
            }
            else
            {
                Debug.LogError($"[Character] {e.Message}");
                SetStatus(ConversationState.Notice, "Something went wrong");
            }
        }
        finally
        {
            // A newer turn may already be running; only clean up if this is still the current one.
            if (thisTurn == turnId)
            {
                isBusy = false;
                SetThinking(false);
            }

            if (turnCts == cts)
                turnCts = null;
            cts.Dispose();
        }
    }

    /// <summary>The baseline: full LLM reply, then full TTS, then play.</summary>
    private async UniTask<(string Reply, string Latency)> RespondSequentialAsync(
        List<ChatMessage> messages, Stopwatch total, Stopwatch stage, CancellationToken ct)
    {
        // Streamed under the hood (so tools work), but nothing is spoken until the full reply is in.
        (string reply, int llmTries, string toolLog) = await service.StreamChatAsync(messages, chatModel, null, ct, tools, OnToolCall);
        long llmMs = stage.ElapsedMilliseconds;
        stage.Restart();

        (byte[] pcm, int ttsTries) = await service.SpeakAsync(reply, ttsModel, voice, ct, voiceInstructions);
        long ttsMs = stage.ElapsedMilliseconds;

        // uLipSync reads this AudioSource
        PlayReply(WavUtility.FromPcm16(pcm, TtsSampleRate, "Reply"));
        SetThinking(false);
        CharacterSaid?.Invoke(reply);
        spokenThisTurn = reply;
        SetStatus(ConversationState.Speaking, "Speaking...");

        string latency = $"LLM {llmMs} ms{Tries(llmTries)} | TTS {ttsMs} ms{Tries(ttsTries)} | first audio {total.ElapsedMilliseconds} ms" +
                         ToolSuffix(toolLog);
        return (reply, latency);
    }

    /// <summary>
    /// Streams the LLM reply, cuts it into sentences, starts TTS for each sentence immediately
    /// and plays the clips in order. TTS for later sentences runs while earlier ones are playing.
    /// </summary>
    private async UniTask<(string Reply, string Latency)> RespondStreamingAsync(
        List<ChatMessage> messages, Stopwatch total, CancellationToken ct)
    {
        Queue<(string Sentence, UniTask<AudioClip> Clip)> pending = new();
        StringBuilder buffer = new();
        bool streamFinished = false;
        int sentenceCount = 0;
        long firstTokenMs = -1;
        long firstSentenceMs = -1;
        long firstAudioMs = -1;
        Stopwatch llm = Stopwatch.StartNew();

        void Enqueue(string sentence)
        {
            if (string.IsNullOrWhiteSpace(sentence))
                return;

            if (firstSentenceMs < 0)
                firstSentenceMs = llm.ElapsedMilliseconds;

            sentenceCount++;
            pending.Enqueue((sentence, SynthesizeAsync(sentence, ct)));
        }

        void OnDelta(string delta)
        {
            if (firstTokenMs < 0)
                firstTokenMs = llm.ElapsedMilliseconds;

            buffer.Append(delta);
            while (TryCutSentence(buffer, minSentenceChars, splitFirstChunkOnComma && sentenceCount == 0, maxChunkCharsBeforeComma, out string sentence))
                Enqueue(sentence);
        }

        async UniTask PlayQueueAsync()
        {
            StringBuilder spoken = new();

            while (true)
            {
                if (pending.Count == 0)
                {
                    if (streamFinished)
                        return;

                    await UniTask.Yield(PlayerLoopTiming.Update, ct);
                    continue;
                }

                (string sentence, UniTask<AudioClip> clipTask) = pending.Dequeue();
                AudioClip clip = await clipTask;

                if (firstAudioMs < 0)
                {
                    firstAudioMs = total.ElapsedMilliseconds;
                    SetThinking(false);
                    SetStatus(ConversationState.Speaking, "Speaking...");
                }

                spoken.Append(sentence).Append(' ');
                spokenThisTurn = spoken.ToString();
                CharacterSaid?.Invoke(spoken.ToString().TrimEnd());

                PlayReply(clip);
                await UniTask.WaitWhile(() => audioSource.isPlaying, cancellationToken: ct);
            }
        }

        UniTask playback = PlayQueueAsync();
        string reply;
        int llmTries;
        string toolLog;
        long llmTotalMs;

        try
        {
            (reply, llmTries, toolLog) = await service.StreamChatAsync(messages, chatModel, OnDelta, ct, tools, OnToolCall);
            llmTotalMs = llm.ElapsedMilliseconds;

            // Whatever is left after the last sentence end (or a reply with no punctuation at all).
            Enqueue(buffer.ToString().Trim());
            buffer.Clear();
        }
        finally
        {
            streamFinished = true;
        }

        await playback;
        SetStatus(ConversationState.Idle, "Hold to talk");

        string latency =
            $"first token {firstTokenMs} ms | first sentence {firstSentenceMs} ms | LLM total {llmTotalMs} ms{Tries(llmTries)} | " +
            $"{sentenceCount} sentences | first audio {firstAudioMs} ms" + ToolSuffix(toolLog);
        return (reply, latency);
    }

    private void OnToolCall(ChatTool tool) =>
        SetStatus(ConversationState.Thinking, string.IsNullOrEmpty(tool.StatusText) ? "Looking it up..." : tool.StatusText);

    private void SetStatus(ConversationState state, string text)
    {
        State = state;
        StateChanged?.Invoke(state);
        StatusChanged?.Invoke(text);
    }

    private static string ToolSuffix(string toolLog) => string.IsNullOrEmpty(toolLog) ? "" : $" | tools: {toolLog}";

    private async UniTask<AudioClip> SynthesizeAsync(string sentence, CancellationToken ct)
    {
        (byte[] pcm, int _) = await service.SpeakAsync(sentence, ttsModel, voice, ct, voiceInstructions);
        return WavUtility.FromPcm16(pcm, TtsSampleRate, "ReplySentence");
    }

    /// <summary>
    /// Cuts the first complete sentence off the buffer. A sentence ends at . ! or ? followed by whitespace,
    /// so decimals like 3.5 are not split. Short fragments stay in the buffer until minChars is reached.
    /// With allowComma, a comma followed by whitespace also counts as an end (used for the first chunk only).
    /// Past commaAfterChars characters, any chunk may end at a comma, so no chunk gets long enough to cause a gap.
    /// </summary>
    private static bool TryCutSentence(StringBuilder buffer, int minChars, bool allowComma, int commaAfterChars, out string sentence)
    {
        for (int i = 0; i < buffer.Length - 1; i++)
        {
            bool commaAllowed = allowComma || (commaAfterChars > 0 && i + 1 >= commaAfterChars);
            bool isEnd = buffer[i] is '.' or '!' or '?' || (commaAllowed && buffer[i] == ',');
            if (!isEnd || !char.IsWhiteSpace(buffer[i + 1]) || i + 1 < minChars)
                continue;

            sentence = buffer.ToString(0, i + 1).Trim();
            buffer.Remove(0, i + 1);
            return true;
        }

        sentence = null;
        return false;
    }

    private async UniTask<(List<ChatMessage> Messages, int FactsUsed, string RetrievalInfo)> BuildMessagesAsync(
        string transcript, CancellationToken ct)
    {
        List<ChatMessage> messages = new() { new ChatMessage("system", systemPrompt) };
        int factsUsed = 0;
        string retrievalInfo = "no knowledge base";

        if (knowledgeBase != null)
        {
            (string context, int count, long milliseconds, string retrievalMode) = await knowledgeBase.BuildContextAsync(transcript, ct);
            factsUsed = count;
            retrievalInfo = $"{retrievalMode} {milliseconds} ms";

            if (count > 0)
                messages.Add(new ChatMessage("system",
                    $"Relevant facts from the knowledge base. Prefer them over your own knowledge and never contradict them:\n{context}"));
        }

        messages.AddRange(history);
        return (messages, factsUsed, retrievalInfo);
    }

    /// <summary>
    /// Keeps what she actually got to say in the history, so the next reply knows she was cut off
    /// instead of acting as if she finished.
    /// </summary>
    private void RememberInterruptedReply(bool userMessageAdded)
    {
        if (!userMessageAdded || string.IsNullOrWhiteSpace(spokenThisTurn))
            return;

        history.Add(new ChatMessage("assistant", $"{spokenThisTurn.Trim()} ... (the user interrupted me here)"));
        TrimHistory();
    }

    private static string Tries(int attempts) => attempts > 1 ? $" ({attempts} tries)" : "";

    private void TrimHistory()
    {
        while (history.Count > maxHistoryMessages)
            history.RemoveAt(0);
    }

    /// <summary>Writes all chunks of the last reply, in playback order, as one WAV file.</summary>
    private void SaveReplyWav()
    {
        if (replySamples.Count == 0)
            return;

        try
        {
            string folder = System.IO.Path.Combine(Application.persistentDataPath, "Replies");
            System.IO.Directory.CreateDirectory(folder);
            string path = System.IO.Path.Combine(folder, $"reply_{DateTime.Now:yyyyMMdd_HHmmss}.wav");

            System.IO.File.WriteAllBytes(path, WavUtility.FromSamples(replySamples.ToArray(), replySampleRate));
            Debug.Log($"[Character] Reply saved: {path}");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[Character] Could not save reply WAV: {e.Message}");
        }
    }

    private void PlayReply(AudioClip clip)
    {
        if (saveRepliesAsWav)
        {
            float[] samples = new float[clip.samples * clip.channels];
            clip.GetData(samples, 0);
            replySamples.AddRange(samples);
            replySampleRate = clip.frequency;
        }

        if (audioSource.clip != null)
            Destroy(audioSource.clip);

        audioSource.clip = clip;
        audioSource.Play();
    }

    private void SetThinking(bool thinking)
    {
        if (thinking != isThinking)
        {
            isThinking = thinking;
            ThinkingChanged?.Invoke(thinking);
        }

        if (animator != null && !string.IsNullOrEmpty(thinkingBoolName))
            animator.SetBool(thinkingBoolName, thinking);
    }

    private static bool TalkKeyDown()
    {
#if ENABLE_INPUT_SYSTEM
        return UnityEngine.InputSystem.Keyboard.current != null &&
               UnityEngine.InputSystem.Keyboard.current.spaceKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.Space);
#endif
    }

    private static bool TalkKeyUp()
    {
#if ENABLE_INPUT_SYSTEM
        return UnityEngine.InputSystem.Keyboard.current != null &&
               UnityEngine.InputSystem.Keyboard.current.spaceKey.wasReleasedThisFrame;
#else
        return Input.GetKeyUp(KeyCode.Space);
#endif
    }
}
