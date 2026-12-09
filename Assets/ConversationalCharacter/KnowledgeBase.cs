using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>
/// Retrieval for RAG over a JSON TextAsset.
/// Embeddings mode: every entry is embedded once (cached on disk), each question is embedded at runtime,
/// and the entries closest in meaning (cosine similarity) are returned as prompt context.
/// Keyword mode: the original exact-word matching, also used as a fallback if embeddings are unavailable.
/// </summary>
public class KnowledgeBase : MonoBehaviour
{
    public enum RetrievalMode
    {
        Keyword,
        Embeddings
    }

    [SerializeField] private TextAsset knowledgeJson;
    [SerializeField] private RetrievalMode mode = RetrievalMode.Embeddings;
    [SerializeField] private int topK = 4;

    [Header("Embeddings")]
    [SerializeField] private string embeddingModel = "text-embedding-3-small";
    [Tooltip("Entries scoring below this cosine similarity are ignored. Raise it if irrelevant facts slip in.")]
    [Range(0f, 1f)]
    [SerializeField] private float minSimilarity = 0.3f;
    [Tooltip("Store entry embeddings on disk so they are only recomputed when the JSON changes.")]
    [SerializeField] private bool cacheEmbeddings = true;
    [SerializeField] private bool logMatches = true;

    private KnowledgeEntry[] entries;
    private float[][] entryVectors;
    private OpenAIService service;
    private bool embeddingsReady;

    private string CachePath => Path.Combine(Application.persistentDataPath, "knowledge_embeddings.json");

    /// <summary>Called by the character once the API service exists. Starts embedding the entries in the background.</summary>
    public void Initialize(OpenAIService openAIService)
    {
        service = openAIService;
        EnsureLoaded();

        if (mode == RetrievalMode.Embeddings && entries.Length > 0)
            PrepareEmbeddingsAsync(this.GetCancellationTokenOnDestroy()).Forget();
    }

    /// <summary>Returns the most relevant entries as a bullet list, plus how many, how long it took and which mode ran.</summary>
    public async UniTask<(string Context, int Count, long Milliseconds, string Mode)> BuildContextAsync(string query, CancellationToken ct)
    {
        EnsureLoaded();
        Stopwatch watch = Stopwatch.StartNew();

        // Pinned entries go into every prompt, so the core pitch never depends on how a question is phrased.
        (string pinned, int pinnedCount) = PinnedContext();

        if (mode == RetrievalMode.Embeddings && embeddingsReady && service != null)
        {
            try
            {
                (float[][] queryVectors, int _) = await service.EmbedAsync(new[] { query }, embeddingModel, ct);
                (string context, int count) = SelectByEmbedding(queryVectors[0]);
                return (pinned + context, pinnedCount + count, watch.ElapsedMilliseconds, $"embeddings, {pinnedCount} pinned");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[KnowledgeBase] Embedding the question failed, using keywords instead: {e.Message}");
            }
        }

        (string keywordContext, int keywordCount) = SelectByKeyword(query);
        string label = mode == RetrievalMode.Embeddings ? "keyword fallback" : "keyword";
        return (pinned + keywordContext, pinnedCount + keywordCount, watch.ElapsedMilliseconds, $"{label}, {pinnedCount} pinned");
    }

    private (string Context, int Count) PinnedContext()
    {
        StringBuilder context = new();
        int count = 0;

        foreach (KnowledgeEntry entry in entries)
        {
            if (!entry.pinned)
                continue;

            context.AppendLine($"- {entry.text}");
            count++;
        }

        return (context.ToString(), count);
    }

    private void EnsureLoaded()
    {
        if (entries != null)
            return;

        if (knowledgeJson == null)
        {
            Debug.LogWarning("[KnowledgeBase] No JSON assigned.");
            entries = Array.Empty<KnowledgeEntry>();
            return;
        }

        entries = JsonUtility.FromJson<KnowledgeFile>(knowledgeJson.text).entries ?? Array.Empty<KnowledgeEntry>();
        Debug.Log($"[KnowledgeBase] Loaded {entries.Length} entries.");
    }

    #region Embeddings

    private async UniTaskVoid PrepareEmbeddingsAsync(CancellationToken ct)
    {
        string[] texts = new string[entries.Length];
        for (int i = 0; i < entries.Length; i++)
            texts[i] = entries[i].text;

        string signature = ComputeSignature(texts);

        if (cacheEmbeddings && TryLoadCache(signature, out float[][] cached))
        {
            entryVectors = cached;
            embeddingsReady = true;
            Debug.Log($"[KnowledgeBase] Embeddings loaded from cache ({entryVectors.Length} entries).");
            return;
        }

        try
        {
            Stopwatch watch = Stopwatch.StartNew();
            (float[][] vectors, int _) = await service.EmbedAsync(texts, embeddingModel, ct);
            entryVectors = vectors;
            embeddingsReady = true;
            Debug.Log($"[KnowledgeBase] Embedded {vectors.Length} entries in {watch.ElapsedMilliseconds} ms.");

            if (cacheEmbeddings)
                SaveCache(signature, vectors);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[KnowledgeBase] Could not embed entries, using keywords for now: {e.Message}");
        }
    }

    private (string Context, int Count) SelectByEmbedding(float[] queryVector)
    {
        List<(int Index, float Score)> scored = new();
        for (int i = 0; i < entryVectors.Length; i++)
        {
            if (entries[i].pinned)
                continue; // already in the prompt

            float score = CosineSimilarity(queryVector, entryVectors[i]);
            if (score >= minSimilarity)
                scored.Add((i, score));
        }

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        int count = Mathf.Min(topK, scored.Count);

        StringBuilder context = new();
        StringBuilder log = new();
        for (int i = 0; i < count; i++)
        {
            string text = entries[scored[i].Index].text;
            context.AppendLine($"- {text}");
            log.AppendLine($"  {scored[i].Score:0.00}  {Shorten(text)}");
        }

        if (logMatches)
            Debug.Log($"[KnowledgeBase] {count} match(es) by meaning:\n{log}");

        return (context.ToString(), count);
    }

    private static float CosineSimilarity(float[] a, float[] b)
    {
        float dot = 0f;
        float lengthA = 0f;
        float lengthB = 0f;

        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            lengthA += a[i] * a[i];
            lengthB += b[i] * b[i];
        }

        return dot / (Mathf.Sqrt(lengthA) * Mathf.Sqrt(lengthB) + 1e-8f);
    }

    private string ComputeSignature(string[] texts)
    {
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(embeddingModel + "\n" + string.Join("\n", texts)));
        return BitConverter.ToString(hash).Replace("-", "");
    }

    private bool TryLoadCache(string signature, out float[][] vectors)
    {
        vectors = null;

        try
        {
            if (!File.Exists(CachePath))
                return false;

            EmbeddingCache cache = JsonUtility.FromJson<EmbeddingCache>(File.ReadAllText(CachePath));
            if (cache == null || cache.signature != signature || cache.vectors == null || cache.vectors.Length != entries.Length)
                return false;

            vectors = new float[cache.vectors.Length][];
            for (int i = 0; i < cache.vectors.Length; i++)
                vectors[i] = cache.vectors[i].values;

            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[KnowledgeBase] Ignoring unreadable cache: {e.Message}");
            return false;
        }
    }

    private void SaveCache(string signature, float[][] vectors)
    {
        try
        {
            EmbeddingCache cache = new() { signature = signature, vectors = new CachedVector[vectors.Length] };
            for (int i = 0; i < vectors.Length; i++)
                cache.vectors[i] = new CachedVector { values = vectors[i] };

            File.WriteAllText(CachePath, JsonUtility.ToJson(cache));
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[KnowledgeBase] Could not write cache: {e.Message}");
        }
    }

    #endregion

    #region Keywords

    private (string Context, int Count) SelectByKeyword(string query)
    {
        string lowerQuery = query.ToLowerInvariant();
        List<(KnowledgeEntry Entry, int Score)> scored = new();

        foreach (KnowledgeEntry entry in entries)
        {
            if (entry.pinned)
                continue; // already in the prompt

            int score = 0;
            foreach (string keyword in entry.keywords)
                if (lowerQuery.Contains(keyword.ToLowerInvariant())) score++;

            if (score > 0)
                scored.Add((entry, score));
        }

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        int count = Mathf.Min(topK, scored.Count);

        StringBuilder context = new();
        for (int i = 0; i < count; i++)
            context.AppendLine($"- {scored[i].Entry.text}");

        return (context.ToString(), count);
    }

    #endregion

    private static string Shorten(string text) => text.Length <= 80 ? text : text.Substring(0, 77) + "...";

    [Serializable]
    private class KnowledgeFile
    {
        public KnowledgeEntry[] entries;
    }

    [Serializable]
    private class KnowledgeEntry
    {
        public string[] keywords;
        public string text;
        /// <summary>Always included in the prompt, regardless of the question.</summary>
        public bool pinned;
    }

    [Serializable]
    private class EmbeddingCache
    {
        public string signature;
        public CachedVector[] vectors;
    }

    [Serializable]
    private class CachedVector
    {
        public float[] values;
    }
}
