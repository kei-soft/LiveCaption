using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
namespace LiveCaption;

/// <summary>인식된 자막을 한국어로 번역한다. sourceLang은 Whisper 언어 코드(ja, en, zh ...).</summary>
public interface ITranslator : IDisposable
{
    Task<string> ToKoreanAsync(string text, string sourceLang, CancellationToken token);
}

#region DeepL (온라인)
/// <summary>DeepL API 키 저장소. Windows DPAPI(현재 사용자)로 암호화해 CONFIGURATION/deepl.key에 저장하고, 없으면 환경 변수 DEEPL_API_KEY를 쓴다.</summary>
public static class DeepLKey
{
    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "CONFIGURATION", "deepl.key");
    public static string? Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException) { }
        return Environment.GetEnvironmentVariable("DEEPL_API_KEY") is { Length: > 0 } env ? env : null;
    }
    /// <summary>빈 문자열이면 저장된 키를 삭제한다.</summary>
    public static void Save(string key)
    {
        if (key.Length == 0) { File.Delete(FilePath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllBytes(FilePath, System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(key), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
    }
}

/// <summary>DeepL REST API. 자막 텍스트가 DeepL 서버로 전송된다. 키가 ":fx"로 끝나면 무료 API 주소를 쓴다.</summary>
public sealed class DeepLTranslator(string key) : ITranslator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    public async Task<string> ToKoreanAsync(string text, string sourceLang, CancellationToken token)
    {
        var host = key.EndsWith(":fx", StringComparison.Ordinal) ? "api-free.deepl.com" : "api.deepl.com";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/v2/translate");
        request.Headers.TryAddWithoutValidation("Authorization", "DeepL-Auth-Key " + key);
        // source_lang은 생략해 DeepL이 감지하게 한다(Whisper가 주는 코드가 DeepL 목록에 없을 수 있다).
        request.Content = JsonContent.Create(new { text = new[] { text }, target_lang = "KO" });
        using var response = await Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        return json.RootElement.GetProperty("translations")[0].GetProperty("text").GetString() ?? "";
    }
    public void Dispose() { }
}
#endregion

#region 오프라인 (NLLB-200 distilled 600M, ONNX)
/// <summary>NLLB-200 ONNX 모델을 CPU에서 greedy로 돌려 한국어로 번역한다. 인터넷이 필요 없고 첫 로드에 수 초가 걸린다.</summary>
public sealed class OfflineTranslator : ITranslator
{
    // 모델 파일(Xenova/nllb-200-distilled-600M). 크기와 SHA-256은 공식 배포 파일 기준이다.
    public static readonly (string Name, string Remote, long Bytes, string Sha256)[] Files =
    [
        ("sentencepiece.bpe.model", "sentencepiece.bpe.model", 4852054, "14bb8dfb35c0ffdea7bc01e56cea38b9e3d5efcdcb9c251d6b40538e1aab555a"),
        ("encoder_model_quantized.onnx", "onnx/encoder_model_quantized.onnx", 419120483, "5cde664eacba07a62f198857ec6c06e09572b1ebb77c8137f1fa99ac604a3a28"),
        ("decoder_model_merged_quantized.onnx", "onnx/decoder_model_merged_quantized.onnx", 475505771, "dd66608c2a4194e78f95548fa0e64f24302303698c5b09fa8e1f9e16ec00676b"),
    ];
    public static string Directory_ => Path.Combine(ModelStore.DirectoryPath, "nllb-200-distilled-600M");
    public static bool IsInstalled() => Files.All(f => File.Exists(Path.Combine(Directory_, f.Name)) && new FileInfo(Path.Combine(Directory_, f.Name)).Length == f.Bytes);

    /// <summary>없는 파일만 내려받는다. progress는 전체 진행률(0~100).</summary>
    public static async Task DownloadAsync(IProgress<double> progress, CancellationToken token)
    {
        long done = 0, all = Files.Sum(f => f.Bytes);
        foreach (var f in Files)
        {
            var path = Path.Combine(Directory_, f.Name);
            if (!(File.Exists(path) && new FileInfo(path).Length == f.Bytes))
            {
                var before = done;
                await ModelStore.DownloadFileAsync($"https://huggingface.co/Xenova/nllb-200-distilled-600M/resolve/main/{f.Remote}", path, f.Bytes, f.Sha256,
                    new Progress<double>(p => progress.Report(100.0 * (before + f.Bytes * p / 100) / all)), token);
            }
            done += f.Bytes;
        }
    }

    // Whisper 언어 코드 → NLLB 언어 토큰 id (facebook/nllb-200 FAIRSEQ_LANGUAGE_CODES 순서: 256001 + index)
    private static readonly Dictionary<string, int> LanguageIds = new()
    {
        ["en"] = 256047, ["ja"] = 256079, ["zh"] = 256200, ["es"] = 256161, ["fr"] = 256057, ["de"] = 256042, ["ru"] = 256147, ["ko"] = 256098,
    };
    private const int Eos = 2, Unk = 3, FirstText = 4, LanguageStart = 256001, Heads = 16, HeadDim = 64;

    private readonly Microsoft.ML.Tokenizers.SentencePieceTokenizer tokenizer;
    private readonly Microsoft.ML.OnnxRuntime.InferenceSession encoder, decoder;
    private readonly SemaphoreSlim gate = new(1, 1); // 세션은 한 번에 하나씩만 쓴다.

    public OfflineTranslator(string? directory = null)
    {
        directory ??= Directory_;
        using var spm = File.OpenRead(Path.Combine(directory, Files[0].Name));
        tokenizer = Microsoft.ML.Tokenizers.SentencePieceTokenizer.Create(spm, addBeginningOfSentence: false, addEndOfSentence: false);
        var options = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4) };
        encoder = new(Path.Combine(directory, Files[1].Name), options);
        decoder = new(Path.Combine(directory, Files[2].Name), options);
    }

    public async Task<string> ToKoreanAsync(string text, string sourceLang, CancellationToken token)
    {
        if (!LanguageIds.TryGetValue(sourceLang, out var source)) throw new NotSupportedException($"오프라인 번역이 지원하지 않는 언어: {sourceLang}");
        await gate.WaitAsync(token);
        try { return await Task.Run(() => Translate(text, source, token), token); }
        finally { gate.Release(); }
    }

    private string Translate(string text, int sourceId, CancellationToken token)
    {
        // 입력: [원문 언어] + 토큰 + </s>. SentencePiece id → fairseq id는 +1 (unk는 3).
        var ids = new List<long> { sourceId };
        ids.AddRange(tokenizer.EncodeToIds(text).Select(i => i == 0 ? (long)Unk : i + 1));
        ids.Add(Eos);
        var n = ids.Count;
        var inputIds = new DenseTensor<long>(ids.ToArray(), [1, n]);
        var mask = new DenseTensor<long>(Enumerable.Repeat(1L, n).ToArray(), [1, n]);

        using var encoded = encoder.Run([NamedOnnxValue.CreateFromTensor("input_ids", inputIds), NamedOnnxValue.CreateFromTensor("attention_mask", mask)]);
        var hidden = encoded.First().AsTensor<float>();
        var hiddenCopy = new DenseTensor<float>(hidden.ToArray(), hidden.Dimensions.ToArray());

        // 디코더 KV 캐시: 첫 스텝은 빈 캐시로 전체 입력을 넣고, 이후는 마지막 토큰만 넣는다.
        var past = new Dictionary<string, DenseTensor<float>>();
        foreach (var name in decoder.InputMetadata.Keys.Where(k => k.StartsWith("past_key_values.", StringComparison.Ordinal)))
            past[name] = new DenseTensor<float>([1, Heads, 0, HeadDim]);

        var output = new List<int>();
        var generated = new List<long> { Eos, LanguageIds["ko"] }; // 디코더 시작: </s>, 목표 언어
        var maxNew = Math.Min(200, n * 3 + 10);
        for (var step = 0; step < maxNew; step++)
        {
            token.ThrowIfCancellationRequested();
            var useCache = step > 0;
            var current = useCache ? [generated[^1]] : generated.ToArray();
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("encoder_attention_mask", mask),
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(current, [1, current.Length])),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hiddenCopy),
                NamedOnnxValue.CreateFromTensor("use_cache_branch", new DenseTensor<bool>(new[] { useCache }, [1])),
            };
            inputs.AddRange(past.Select(p => NamedOnnxValue.CreateFromTensor(p.Key, p.Value)));
            using var result = decoder.Run(inputs);
            foreach (var r in result.Where(r => r.Name.StartsWith("present.", StringComparison.Ordinal)))
            {
                var key = "past_key_values." + r.Name["present.".Length..];
                // 인코더 KV는 첫 스텝 값을 계속 쓴다(이후 스텝의 출력은 비어 있을 수 있다).
                if (step > 0 && key.Contains(".encoder.", StringComparison.Ordinal)) continue;
                var t = r.AsTensor<float>();
                past[key] = new DenseTensor<float>(t.ToArray(), t.Dimensions.ToArray());
            }
            var logits = result.First(r => r.Name == "logits").AsTensor<float>();
            var vocab = logits.Dimensions[2]; var last = logits.Dimensions[1] - 1;
            var best = 0; var bestValue = float.MinValue;
            for (var v = 0; v < vocab; v++) { var x = logits[0, last, v]; if (x > bestValue) { bestValue = x; best = v; } }
            if (best == Eos) break;
            generated.Add(best);
            if (best >= FirstText && best < LanguageStart) output.Add(best - 1); // fairseq id → SentencePiece id
        }
        return tokenizer.Decode(output).Trim();
    }

    public void Dispose() { encoder.Dispose(); decoder.Dispose(); gate.Dispose(); }
}
#endregion
