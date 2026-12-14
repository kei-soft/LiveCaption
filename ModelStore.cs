using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace LiveCaption;

/// <summary>배포 모델 정보. Bytes/Sha256은 Hugging Face 공식 파일 기준이며 다운로드 검증에 쓴다.</summary>
public sealed record ModelInfo(string Id, string Size, long Bytes, string Sha256, string Description)
{
    public string FileName => $"ggml-{Id}.bin";
}

/// <summary>모델 목록, 저장 위치, 선택 설정, 다운로드를 담당한다.</summary>
public static class ModelStore
{
    #region 모델 목록 및 경로
    public static readonly ModelInfo[] Models =
    [
        new("small", "488 MB", 487601967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", "가벼운 모델 · GPU 없는 PC에서 먼저 사용해 보세요."),
        new("large-v3-turbo-q5_0", "574 MB", 574041195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", "추천 · 실시간 자막을 위한 빠른 Turbo 모델, 메모리 사용량 절약"),
        new("large-v3-turbo", "1.62 GB", 1624555275, "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", "양자화하지 않은 Turbo 모델 · GPU 사용 권장"),
        new("large-v3-q5_0", "1.08 GB", 1081140203, "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1", "대형 모델 · Turbo보다 많은 연산이 필요합니다. GPU 사용 권장")
    ];
    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "MODEL");
    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "CONFIGURATION", "model.json");
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    public static string GetPath(ModelInfo model) => Path.Combine(DirectoryPath, model.FileName);
    /// <summary>크기만 비교한다. SHA-256은 다운로드 시점에만 검증한다.</summary>
    public static bool IsInstalled(ModelInfo model) => File.Exists(GetPath(model)) && new FileInfo(GetPath(model)).Length == model.Bytes;

    #endregion

    #region 선택 저장/복원
    /// <summary>저장된 선택을 반환한다. 없거나 깨졌으면 설치된 모델 중 추천(Turbo q5_0)을 우선 고른다.</summary>
    public static string? LoadSelection()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var path = JsonSerializer.Deserialize<string>(File.ReadAllText(SettingsPath));
                if (File.Exists(path)) return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return Models.OrderBy(m => m.Id == "large-v3-turbo-q5_0" ? 0 : 1).Where(IsInstalled).Select(GetPath).FirstOrDefault();
    }

    /// <summary>임시 파일에 쓴 뒤 교체해서 저장 중 손상을 막는다.</summary>
    public static void SaveSelection(string? path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(path));
        File.Move(temporary, SettingsPath, true);
    }

    #endregion

    #region 다운로드
    /// <summary>임시(.part) 파일로 받아 크기·SHA-256 검증 후 교체한다. 실패/취소 시 기존 파일은 보존한다.</summary>
    public static Task DownloadAsync(ModelInfo model, IProgress<double> progress, CancellationToken token) =>
        DownloadFileAsync($"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{model.FileName}", GetPath(model), model.Bytes, model.Sha256, progress, token);

    /// <summary>임의의 파일을 받아 크기·SHA-256을 검증한 뒤 target으로 교체한다. 번역 모델 등에도 쓴다.</summary>
    public static async Task DownloadFileAsync(string url, string target, long bytes, string sha256, IProgress<double> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
            {
                var buffer = new byte[131072];
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > bytes) throw new InvalidDataException("모델의 크기가 공식 배포 파일과 다릅니다.");
                    hash.AppendData(buffer, 0, count);
                    await destination.WriteAsync(buffer.AsMemory(0, count), token);
                    progress.Report(100.0 * total / bytes);
                }
            }
            if (total != bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("모델 파일 검증에 실패했습니다. 다시 내려받아 주세요.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    #endregion
}

/// <summary>마지막으로 고른 입력 소스·인식 언어·번역 방식(콤보박스 번호). CONFIGURATION/ui.json에 저장한다.</summary>
public sealed record UiSettings(int Source, int Language, int Translation)
{
    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "CONFIGURATION", "ui.json");
    public static UiSettings? Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    /// <summary>저장 실패는 앱 동작에 영향이 없으므로 무시한다.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
