using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>
/// A function the LLM may ask us to call (OpenAI "tool calling").
/// Execute receives the arguments as a JSON string and returns the result as text for the model.
/// </summary>
public class ChatTool
{
    public string Name;
    public string Description;
    /// <summary>JSON Schema for the arguments, e.g. {"type":"object","properties":{...},"required":[...]}</summary>
    public string ParametersJson;
    /// <summary>Optional status line to show while the tool runs.</summary>
    public string StatusText;
    public Func<string, CancellationToken, UniTask<string>> Execute;
}

/// <summary>
/// Thin wrapper around the OpenAI endpoints the character needs: transcription, chat (streamed, with tools) and speech.
/// Every call has a timeout and retries on timeouts, connection errors, 429 and 5xx.
/// </summary>
public class OpenAIService
{
    private const string BaseUrl = "https://api.openai.com/v1";

    private readonly string apiKey;

    /// <summary>Stall timeout: seconds with no bytes moving before an attempt is aborted and retried. Not a limit on total duration.</summary>
    public int TimeoutSeconds { get; set; } = 8;

    /// <summary>Total attempts per call, including the first.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>How many rounds of tool calls the model may make before it has to answer.</summary>
    public int MaxToolRounds { get; set; } = 2;

    public OpenAIService(string apiKey)
    {
        this.apiKey = apiKey;
    }

    #region Speech-to-text

    /// <summary>Speech-to-text. Sends a WAV file, returns the transcript.</summary>
    public async UniTask<(string Text, int Attempts)> TranscribeAsync(byte[] wav, string model, CancellationToken ct)
    {
        (byte[] data, int attempts) = await SendWithRetryAsync("STT", () =>
        {
            List<IMultipartFormSection> form = new()
            {
                new MultipartFormDataSection("model", model),
                new MultipartFormFileSection("file", wav, "speech.wav", "audio/wav")
            };
            return UnityWebRequest.Post($"{BaseUrl}/audio/transcriptions", form);
        }, ct);

        TranscriptionResponse response = JsonUtility.FromJson<TranscriptionResponse>(Encoding.UTF8.GetString(data));
        return (response.text, attempts);
    }

    #endregion

    #region Chat

    /// <summary>
    /// Streaming LLM call with optional tools. onDelta (may be null) fires on the main thread for every text fragment.
    /// If the model asks for a tool, the tool runs, its result is sent back and the answer streams in a second round.
    /// </summary>
    public async UniTask<(string Text, int Attempts, string ToolLog)> StreamChatAsync(
        List<ChatMessage> messages, string model, Action<string> onDelta, CancellationToken ct,
        IReadOnlyList<ChatTool> tools = null, Action<ChatTool> onToolCall = null)
    {
        List<string> conversation = new();
        foreach (ChatMessage message in messages)
            conversation.Add(MessageJson(message.role, message.content));

        StringBuilder text = new();
        StringBuilder toolLog = new();
        int attempts = 0;

        for (int round = 0; ; round++)
        {
            bool offerTools = tools != null && tools.Count > 0 && round < MaxToolRounds;
            string body = ChatBodyJson(model, conversation, offerTools ? tools : null);

            (SseDownloadHandler handler, int roundAttempts) = await SendStreamAsync(body, onDelta, ct);
            attempts += roundAttempts;

            if (handler.FullText.Length > 0)
            {
                if (text.Length > 0)
                    text.Append(' ');
                text.Append(handler.FullText);
            }

            List<StreamedToolCall> calls = handler.GetToolCalls();
            if (calls.Count == 0 || !offerTools)
                return (text.ToString(), attempts, toolLog.ToString().TrimEnd(' ', '|'));

            // The model's tool request has to go back into the conversation, followed by one result per call.
            conversation.Add(AssistantToolCallsJson(handler.FullText, calls));

            foreach (StreamedToolCall call in calls)
            {
                string result = await RunToolAsync(tools, call, onToolCall, toolLog, ct);
                conversation.Add(ToolResultJson(call.Id, result));
            }
        }
    }

    /// <summary>Non-streaming LLM call without tools. Kept for reference; the character uses StreamChatAsync.</summary>
    public async UniTask<(string Text, int Attempts)> ChatAsync(List<ChatMessage> messages, string model, CancellationToken ct)
    {
        string json = JsonUtility.ToJson(new ChatRequest { model = model, messages = messages.ToArray() });

        (byte[] data, int attempts) = await SendWithRetryAsync("LLM",
            () => CreateJsonRequest($"{BaseUrl}/chat/completions", json), ct);

        ChatResponse response = JsonUtility.FromJson<ChatResponse>(Encoding.UTF8.GetString(data));
        return (response.choices[0].message.content, attempts);
    }

    private static async UniTask<string> RunToolAsync(
        IReadOnlyList<ChatTool> tools, StreamedToolCall call, Action<ChatTool> onToolCall, StringBuilder toolLog, CancellationToken ct)
    {
        ChatTool tool = null;
        foreach (ChatTool candidate in tools)
            if (candidate.Name == call.Name) tool = candidate;

        Stopwatch watch = Stopwatch.StartNew();
        string result;

        if (tool == null)
        {
            result = $"Unknown tool {call.Name}.";
        }
        else
        {
            onToolCall?.Invoke(tool);
            try
            {
                result = await tool.Execute(call.Arguments, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Tools] {call.Name} failed: {e.Message}");
                result = $"The {call.Name} lookup failed, tell the user it is unavailable right now.";
            }
        }

        Debug.Log($"[Tools] {call.Name}({call.Arguments}) -> {result} ({watch.ElapsedMilliseconds} ms)");
        toolLog.Append($"{call.Name} {watch.ElapsedMilliseconds} ms | ");
        return result;
    }

    /// <summary>Sends one streaming request. Retries only if the request failed before anything came in.</summary>
    private async UniTask<(SseDownloadHandler Handler, int Attempts)> SendStreamAsync(string body, Action<string> onDelta, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            SseDownloadHandler handler = new(onDelta);
            using UnityWebRequest request = new($"{BaseUrl}/chat/completions", UnityWebRequest.kHttpVerbPOST)
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body)),
                downloadHandler = handler
            };
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", $"Bearer {apiKey}");

            bool stalled = await SendWithStallDetectionAsync(request, ct);
            if (!stalled && request.result == UnityWebRequest.Result.Success)
                return (handler, attempt);

            long code = request.responseCode;
            string error = stalled ? $"no data for {TimeoutSeconds} s" : request.error;
            bool retryable = !handler.ReceivedAnything && (stalled || IsRetryable(request));

            if (retryable && attempt < MaxAttempts)
            {
                Debug.LogWarning($"[OpenAI] LLM stream attempt {attempt} failed ({error}, code {code}). Retrying...");
                continue;
            }

            throw new Exception($"OpenAI LLM stream failed after {attempt} attempt(s) ({error}, code {code}): {handler.RawText}");
        }
    }

    #endregion

    #region Embeddings

    /// <summary>
    /// Turns texts into embedding vectors (lists of numbers that capture meaning). One request for all inputs.
    /// </summary>
    public async UniTask<(float[][] Vectors, int Attempts)> EmbedAsync(string[] inputs, string model, CancellationToken ct)
    {
        string json = JsonUtility.ToJson(new EmbeddingRequest { model = model, input = inputs });

        (byte[] data, int attempts) = await SendWithRetryAsync("Embeddings",
            () => CreateJsonRequest($"{BaseUrl}/embeddings", json), ct);

        EmbeddingResponse response = JsonUtility.FromJson<EmbeddingResponse>(Encoding.UTF8.GetString(data));
        float[][] vectors = new float[inputs.Length][];
        foreach (EmbeddingData item in response.data)
            vectors[item.index] = item.embedding;

        return (vectors, attempts);
    }

    #endregion

    #region Text-to-speech

    /// <summary>Text-to-speech. Returns raw 24 kHz 16-bit mono PCM bytes.</summary>
    /// <param name="instructions">Tone/style guidance. Only gpt-4o-mini-tts supports it; leave empty for tts-1 / tts-1-hd.</param>
    public async UniTask<(byte[] Pcm, int Attempts)> SpeakAsync(string text, string model, string voice, CancellationToken ct, string instructions = "")
    {
        // JsonUtility can't omit fields, so use a separate request type when there are no instructions.
        string json = string.IsNullOrWhiteSpace(instructions)
            ? JsonUtility.ToJson(new SpeechRequest { model = model, voice = voice, input = text, response_format = "pcm" })
            : JsonUtility.ToJson(new SpeechRequestWithInstructions
            {
                model = model, voice = voice, input = text, response_format = "pcm", instructions = instructions
            });

        return await SendWithRetryAsync("TTS",
            () => CreateJsonRequest($"{BaseUrl}/audio/speech", json), ct);
    }

    #endregion

    #region HTTP

    private static UnityWebRequest CreateJsonRequest(string url, string json)
    {
        UnityWebRequest request = new(url, UnityWebRequest.kHttpVerbPOST)
        {
            uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
            downloadHandler = new DownloadHandlerBuffer()
        };
        request.SetRequestHeader("Content-Type", "application/json");
        return request;
    }

    /// <summary>
    /// A UnityWebRequest can only be sent once, so each attempt builds a fresh one from the factory.
    /// </summary>
    private async UniTask<(byte[] Data, int Attempts)> SendWithRetryAsync(string label, Func<UnityWebRequest> createRequest, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using UnityWebRequest request = createRequest();
            request.SetRequestHeader("Authorization", $"Bearer {apiKey}");

            bool stalled = await SendWithStallDetectionAsync(request, ct);
            if (!stalled && request.result == UnityWebRequest.Result.Success)
                return (request.downloadHandler.data, attempt);

            long code = request.responseCode;
            string error = stalled ? $"no data for {TimeoutSeconds} s" : request.error;

            if ((stalled || IsRetryable(request)) && attempt < MaxAttempts)
            {
                Debug.LogWarning($"[OpenAI] {label} attempt {attempt} failed ({error}, code {code}). Retrying...");
                continue;
            }

            string body = !stalled && request.downloadHandler?.data != null
                ? Encoding.UTF8.GetString(request.downloadHandler.data)
                : "";
            throw new Exception($"OpenAI {label} failed after {attempt} attempt(s) ({error}, code {code}): {body}");
        }
    }

    private static bool IsRetryable(UnityWebRequest request) =>
        request.result == UnityWebRequest.Result.ConnectionError || request.responseCode == 429 || request.responseCode >= 500;

    /// <summary>
    /// Sends the request with a stall timeout instead of a total timeout: it only gives up when no bytes have moved
    /// (up or down) for TimeoutSeconds. A long but progressing download, like a long sentence of speech, is never cut off.
    /// Returns true if the request was aborted for stalling.
    /// </summary>
    private async UniTask<bool> SendWithStallDetectionAsync(UnityWebRequest request, CancellationToken ct)
    {
        request.timeout = 0; // no total limit; the loop below watches for stalls instead
        UnityWebRequestAsyncOperation operation = request.SendWebRequest();

        ulong lastBytes = 0;
        System.Diagnostics.Stopwatch sinceProgress = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            while (!operation.isDone)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, ct);

                ulong bytes = request.uploadedBytes + request.downloadedBytes;
                if (bytes != lastBytes)
                {
                    lastBytes = bytes;
                    sinceProgress.Restart();
                }
                else if (sinceProgress.Elapsed.TotalSeconds > TimeoutSeconds)
                {
                    request.Abort();
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            request.Abort();
            throw;
        }

        return false;
    }

    #endregion

    #region Hand-built JSON (the chat request mixes message shapes JsonUtility can't express)

    private static string ChatBodyJson(string model, List<string> conversation, IReadOnlyList<ChatTool> tools)
    {
        StringBuilder json = new();
        json.Append("{\"model\":").Append(Quote(model));
        json.Append(",\"stream\":true");
        json.Append(",\"messages\":[").Append(string.Join(",", conversation)).Append(']');

        if (tools != null)
        {
            json.Append(",\"tools\":[");
            for (int i = 0; i < tools.Count; i++)
            {
                if (i > 0)
                    json.Append(',');
                json.Append("{\"type\":\"function\",\"function\":{\"name\":").Append(Quote(tools[i].Name))
                    .Append(",\"description\":").Append(Quote(tools[i].Description))
                    .Append(",\"parameters\":").Append(tools[i].ParametersJson)
                    .Append("}}");
            }
            json.Append(']');
        }

        json.Append('}');
        return json.ToString();
    }

    private static string MessageJson(string role, string content) =>
        "{\"role\":" + Quote(role) + ",\"content\":" + Quote(content) + "}";

    private static string AssistantToolCallsJson(string content, List<StreamedToolCall> calls)
    {
        StringBuilder json = new();
        json.Append("{\"role\":\"assistant\",\"content\":").Append(string.IsNullOrEmpty(content) ? "null" : Quote(content));
        json.Append(",\"tool_calls\":[");
        for (int i = 0; i < calls.Count; i++)
        {
            if (i > 0)
                json.Append(',');
            json.Append("{\"id\":").Append(Quote(calls[i].Id))
                .Append(",\"type\":\"function\",\"function\":{\"name\":").Append(Quote(calls[i].Name))
                .Append(",\"arguments\":").Append(Quote(calls[i].Arguments))
                .Append("}}");
        }
        json.Append("]}");
        return json.ToString();
    }

    private static string ToolResultJson(string toolCallId, string content) =>
        "{\"role\":\"tool\",\"tool_call_id\":" + Quote(toolCallId) + ",\"content\":" + Quote(content) + "}";

    private static string Quote(string value)
    {
        if (value == null)
            return "null";

        StringBuilder json = new(value.Length + 2);
        json.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        json.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        json.Append(c);
                    break;
            }
        }
        json.Append('"');
        return json.ToString();
    }

    #endregion

    #region Streaming parser

    private class StreamedToolCall
    {
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder ArgumentsBuilder = new();
        public string Arguments => ArgumentsBuilder.ToString();
    }

    /// <summary>
    /// Parses server-sent events ("data: {...}" lines) as they arrive. Text deltas are forwarded immediately;
    /// tool call fragments (id, name, arguments in pieces) are stitched together by index.
    /// ReceiveData runs on the main thread, so the callback can touch Unity objects.
    /// </summary>
    private class SseDownloadHandler : DownloadHandlerScript
    {
        private readonly Action<string> onDelta;
        private readonly Decoder decoder = Encoding.UTF8.GetDecoder(); // handles UTF-8 characters split across chunks
        private readonly StringBuilder line = new();
        private readonly StringBuilder fullText = new();
        private readonly StringBuilder rawText = new();
        private readonly SortedDictionary<int, StreamedToolCall> toolCalls = new();

        public bool ReceivedAnything { get; private set; }
        public string FullText => fullText.ToString();
        public string RawText => rawText.ToString();

        public SseDownloadHandler(Action<string> onDelta) : base(new byte[4096])
        {
            this.onDelta = onDelta;
        }

        public List<StreamedToolCall> GetToolCalls() => new(toolCalls.Values);

        protected override bool ReceiveData(byte[] data, int dataLength)
        {
            char[] chars = new char[decoder.GetCharCount(data, 0, dataLength)];
            decoder.GetChars(data, 0, dataLength, chars, 0);

            foreach (char c in chars)
            {
                if (c == '\n')
                {
                    ProcessLine(line.ToString());
                    line.Clear();
                }
                else if (c != '\r')
                {
                    line.Append(c);
                }
            }

            return true;
        }

        private void ProcessLine(string current)
        {
            if (!current.StartsWith("data:"))
            {
                // Error responses come back as plain JSON, keep them for the exception message.
                rawText.AppendLine(current);
                return;
            }

            string payload = current.Substring(5).Trim();
            if (payload == "[DONE]")
                return;

            StreamChunk chunk = JsonUtility.FromJson<StreamChunk>(payload);
            if (chunk?.choices == null || chunk.choices.Length == 0 || chunk.choices[0].delta == null)
                return;

            StreamDelta delta = chunk.choices[0].delta;

            if (delta.tool_calls != null)
            {
                foreach (ToolCallDelta part in delta.tool_calls)
                    AppendToolCall(part);
            }

            if (!string.IsNullOrEmpty(delta.content))
            {
                ReceivedAnything = true;
                fullText.Append(delta.content);
                onDelta?.Invoke(delta.content);
            }
        }

        private void AppendToolCall(ToolCallDelta part)
        {
            ReceivedAnything = true;

            if (!toolCalls.TryGetValue(part.index, out StreamedToolCall call))
            {
                call = new StreamedToolCall();
                toolCalls[part.index] = call;
            }

            if (!string.IsNullOrEmpty(part.id))
                call.Id = part.id;

            if (part.function == null)
                return;

            if (!string.IsNullOrEmpty(part.function.name))
                call.Name += part.function.name;
            if (!string.IsNullOrEmpty(part.function.arguments))
                call.ArgumentsBuilder.Append(part.function.arguments);
        }
    }

    #endregion

    #region JSON data

    [Serializable]
    private class StreamChunk
    {
        public StreamChoice[] choices;
    }

    [Serializable]
    private class StreamChoice
    {
        public StreamDelta delta;
    }

    [Serializable]
    private class StreamDelta
    {
        public string content;
        public ToolCallDelta[] tool_calls;
    }

    [Serializable]
    private class ToolCallDelta
    {
        public int index;
        public string id;
        public FunctionDelta function;
    }

    [Serializable]
    private class FunctionDelta
    {
        public string name;
        public string arguments;
    }

    [Serializable]
    private class TranscriptionResponse
    {
        public string text;
    }

    [Serializable]
    private class EmbeddingRequest
    {
        public string model;
        public string[] input;
    }

    [Serializable]
    private class EmbeddingResponse
    {
        public EmbeddingData[] data;
    }

    [Serializable]
    private class EmbeddingData
    {
        public int index;
        public float[] embedding;
    }

    [Serializable]
    private class ChatRequest
    {
        public string model;
        public ChatMessage[] messages;
    }

    [Serializable]
    private class ChatResponse
    {
        public Choice[] choices;
    }

    [Serializable]
    private class Choice
    {
        public ChatMessage message;
    }

    [Serializable]
    private class SpeechRequest
    {
        public string model;
        public string voice;
        public string input;
        public string response_format;
    }

    [Serializable]
    private class SpeechRequestWithInstructions
    {
        public string model;
        public string voice;
        public string input;
        public string response_format;
        public string instructions;
    }

    #endregion
}

[Serializable]
public class ChatMessage
{
    public string role;
    public string content;

    public ChatMessage() { }

    public ChatMessage(string role, string content)
    {
        this.role = role;
        this.content = content;
    }
}
