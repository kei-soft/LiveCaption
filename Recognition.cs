using System.IO;
using System.Diagnostics;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;
using Whisper.net.LibraryLoader;
namespace LiveCaption;
/// <summary>인식된 자막 한 줄. Start/End는 캡처 시작 기준 시간, Language는 인식 언어(auto면 감지된 언어), Translation은 한국어 번역(없으면 빈 문자열).</summary>
public record CaptionItem(TimeSpan Start, TimeSpan End, string Text, string Language = "", string Translation = "");
/// <summary>오디오 캡처 → 16kHz mono 변환 → Whisper 추론 파이프라인.</summary>
public static class Recognition
{
    #region 네이티브 라이브러리 준비
    static Recognition()
    {
        ExtractNatives();
        // CUDA 13.3의 DLL은 bin\x64에 있다. 시스템 설정 대신 이 프로세스의 검색 경로만 보완한다.
        var cuda = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cuda))
        {
            var folders = new[] { Path.Combine(cuda, "bin", "x64"), Path.Combine(cuda, "bin") }.Where(Directory.Exists);
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, folders) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        }
    }

    /// <summary>
    /// 단일 exe로 발행하면 Whisper 네이티브 DLL이 exe 안에 들어 있다. 사용자 폴더에 한 번 풀어 두고 Whisper.net이 그 폴더의 runtimes를 찾게 한다.
    /// 일반 빌드(리소스 없음)에서는 아무것도 하지 않고 exe 옆 runtimes 폴더를 쓴다.
    /// </summary>
    private static void ExtractNatives()
    {
        var assembly = typeof(Recognition).Assembly;
        var names = assembly.GetManifestResourceNames().Where(n => n.StartsWith("native/", StringComparison.Ordinal)).ToArray();
        if (names.Length == 0) return;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveCaption", "native");
        foreach (var name in names)
        {
            var target = Path.Combine(root, name["native/".Length..].Replace('/', Path.DirectorySeparatorChar));
            using var source = assembly.GetManifestResourceStream(name)!;
            if (File.Exists(target) && new FileInfo(target).Length == source.Length) continue; // 이미 풀려 있음
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = File.Create(temporary)) source.CopyTo(file);
            File.Move(temporary, target, true);
        }
        // LibraryPath는 "runtimes 폴더가 있는 디렉터리 안의 파일 경로"여야 한다(디렉터리만 주면 찾지 못한다).
        RuntimeOptions.LibraryPath = Path.Combine(root, "whisper.dll");
    }
    #endregion

    #region 모델 로딩
    // 오디오 콜백은 데이터를 복사해서 큐에 넣기만 한다. 추론이 밀리면 오래된 패킷을 버린다.
    private record Packet(byte[] Data, long Frame, TimeSpan Start); // Frame: 누락 감지용 누적 프레임, Start: 벽시계 기준 시작 시간

    /// <summary>모델 파일을 로드한다. 비 ASCII 경로는 .NET에서 읽어 메모리 버퍼로 전달한다.</summary>
    internal static async Task<WhisperFactory> LoadModelAsync(string model, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(model);
        if (path.All(char.IsAscii)) return WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseFlashAttention = true });

        // 한글 경로를 네이티브 파일 로더에 전달하지 않고 .NET에서 읽는다.
        // shortcut: 버퍼 로딩은 약 2GB 미만만 지원하며, 더 큰 모델은 영문 경로를 사용한다.
        if (new FileInfo(path).Length > Array.MaxLength)
            throw new IOException("2GB 이상 모델은 한글이 없는 폴더와 파일 이름을 사용해 주세요.");
        var data = await File.ReadAllBytesAsync(path, token);
        token.ThrowIfCancellationRequested();
        return WhisperFactory.FromBuffer(data, new WhisperFactoryOptions { UseFlashAttention = true });
    }
    #endregion

    #region 캡처 및 인식 루프
    /// <summary>캡처를 시작해 2초 구간마다 인식하고 emit(자막)/status(상태)로 알린다. 취소될 때까지 실행한다.</summary>
    public static async Task RunAsync(string model, bool mic, string language, Func<CaptionItem,Task> emit, Func<string,Task> status, CancellationToken token)
    {
        using var factory = await LoadModelAsync(model, token);
        using var processor = CreateProcessor(factory, language);
        token.ThrowIfCancellationRequested();
        using WasapiCapture capture = mic ? new WasapiCapture() : new WasapiLoopbackCapture();
        var format = capture.WaveFormat;
        // 콜백 스레드(생산자) → 인식 루프(소비자) 사이의 큐. 가득 차면 오래된 패킷부터 버린다.
        var queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        long frame = 0;
        // 루프백은 재생음이 없으면 패킷을 보내지 않으므로 샘플 수가 아닌 벽시계로 시간을 잡는다.
        var clock = Stopwatch.StartNew();
        capture.DataAvailable += (_, e) =>
        {
            var data = e.Buffer.AsSpan(0,e.BytesRecorded).ToArray();
            var start = clock.Elapsed - TimeSpan.FromSeconds((double)e.BytesRecorded / format.AverageBytesPerSecond);
            queue.Writer.TryWrite(new Packet(data,frame,start)); frame += e.BytesRecorded / format.BlockAlign;
        };
        capture.RecordingStopped += (_, e) => queue.Writer.TryComplete(e.Exception);
        // buffer: 아직 처리하지 않은 원본 PCM, first: buffer 맨 앞의 시간, expected: 다음에 올 패킷의 프레임 번호
        var buffer = new List<byte>(); long expected = -1; var first = TimeSpan.Zero;
        const int chunkSeconds = 2;
        int chunkBytes = format.SampleRate * format.BlockAlign * chunkSeconds;
        // 실제로 로드된 런타임(CUDA/CPU)을 상태줄에 보여준다.
        var backend = RuntimeOptions.LoadedLibrary?.ToString() ?? "알 수 없음";
        var engine = backend.StartsWith("Cuda", StringComparison.Ordinal) ? "GPU · CUDA" : "CPU · GPU 미사용 (느리면 small 모델 권장)";
        capture.StartRecording();
        try
        {
            await status($"{engine} · {Path.GetFileName(model)} · {chunkSeconds}초 단위 · 소리 대기 중");
            // buffer에 쌓인 2초 단위 구간을 모두 변환·인식한다.
            async Task Drain()
            {
                while (buffer.Count >= chunkBytes)
                {
                    token.ThrowIfCancellationRequested();
                    var bytes = buffer.GetRange(0,chunkBytes).ToArray(); buffer.RemoveRange(0,chunkBytes);
                    var offset = first; first += TimeSpan.FromSeconds(chunkSeconds);
                    // NAudio로 원본 PCM/float를 mono 16kHz float 배열로 변환한다.
                    using var raw = new RawSourceWaveStream(new MemoryStream(bytes), format);
                    ISampleProvider samples = raw.ToSampleProvider();
                    if (samples.WaveFormat.Channels == 2) samples = new StereoToMonoSampleProvider(samples);
                    else if (samples.WaveFormat.Channels != 1) throw new NotSupportedException("모노 또는 스테레오 장치를 사용하세요.");
                    if (samples.WaveFormat.SampleRate != 16000) samples = new WdlResamplingSampleProvider(samples,16000);
                    var audio = new List<float>(); var temp = new float[4096]; int n;
                    while ((n = samples.Read(temp,0,temp.Length)) > 0) audio.AddRange(temp.AsSpan(0,n).ToArray());
                    // 단순 RMS 기준 무음 구간은 추론하지 않는다.
                    if (audio.Count == 0 || Math.Sqrt(audio.Average(x => (double)x*x)) < 0.003) { await status($"{engine} · {Path.GetFileName(model)} · 무음"); continue; }
                    // 추론 시간 측정 → RTF(처리시간/음성길이)가 1보다 크면 실시간보다 느리다.
                    var watch = Stopwatch.StartNew();
                    await foreach (var segment in processor.ProcessAsync(audio.ToArray(),token))
                    {
                        var text = segment.Text.Trim(); if (text.Length > 0) await emit(new CaptionItem(offset+segment.Start,offset+segment.End,text,language == "auto" ? segment.Language : language));
                    }
                    var seconds = watch.Elapsed.TotalSeconds;
                    await status($"{engine} · {Path.GetFileName(model)} · {chunkSeconds}초 음성 처리 {seconds:F2}초 · RTF {seconds / chunkSeconds:F2}" + (seconds > chunkSeconds ? " · 실시간보다 느림: Turbo/small 모델 권장" : ""));
                }
            }
            await foreach (var packet in queue.Reader.ReadAllAsync(token))
            {
                // 큐 누락이나 무음 공백(0.5초 초과)이 있으면 남은 음성을 무음으로 채워 처리하고 새 구간을 시작한다.
                var gap = packet.Start - (first + TimeSpan.FromSeconds((double)buffer.Count / format.AverageBytesPerSecond));
                if (expected != packet.Frame || gap > TimeSpan.FromSeconds(0.5))
                {
                    if (buffer.Count % chunkBytes != 0) buffer.AddRange(new byte[chunkBytes - buffer.Count % chunkBytes]);
                    await Drain(); buffer.Clear(); first = packet.Start;
                }
                expected = packet.Frame + packet.Data.Length / format.BlockAlign;
                buffer.AddRange(packet.Data);
                await Drain();
            }
        }
        finally { capture.StopRecording(); queue.Writer.TryComplete(); }
    }
    #endregion

    #region 프로세서 생성
    /// <summary>실시간용 설정(greedy, temperature 0, 문맥 미사용)으로 프로세서를 만든다. auto면 구간별 언어 감지.</summary>
    internal static WhisperProcessor CreateProcessor(WhisperFactory factory, string language)
    {
        var builder = factory.CreateBuilder().WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 8))
            .WithNoContext().WithGreedySamplingStrategy().WithTemperature(0).WithTemperatureInc(0);
        if (language == "auto") builder.WithLanguageDetection();
        else builder.WithLanguage(language);
        return builder.Build();
    }
    #endregion
}
