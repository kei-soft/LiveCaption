using System.Diagnostics;
using LiveCaption;
using NAudio.Wave;
using Whisper.net.LibraryLoader;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

if (args.Length > 0 && args[0] == "download")
{
    var model = ModelStore.Models.Single(m => m.Id == args[1]);
    var last = -1;
    await ModelStore.DownloadAsync(model, new Progress<double>(value =>
    {
        var step = (int)value / 10;
        if (step != last) { last = step; Console.WriteLine($"DOWNLOAD {model.Id}: {value:F0}%"); }
    }), default);
    Check(ModelStore.IsInstalled(model), "official model downloaded and verified");
    Console.WriteLine(ModelStore.GetPath(model));
    return;
}

if (args.Length > 0 && args[0] == "translate")
{
    // translate <모델 폴더> <언어 코드> <텍스트>
    var load = Stopwatch.StartNew();
    using var translator = new OfflineTranslator(args[1]);
    Console.WriteLine($"LOAD={load.Elapsed.TotalSeconds:F2}s");
    var watch = Stopwatch.StartNew();
    Console.WriteLine("KO " + await translator.ToKoreanAsync(args[3], args[2], default));
    Console.WriteLine($"TIME={watch.Elapsed.TotalSeconds:F2}s");
    return;
}

if (args.Length > 0 && args[0] == "benchmark")
{
    if (args.Contains("cpu")) RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
    using var wav = new WaveFileReader(args[2]);
    var samples = wav.ToSampleProvider();
    if (samples.WaveFormat.SampleRate != 16000 || samples.WaveFormat.Channels != 1) throw new Exception("Expected mono 16 kHz WAV");
    var audio = new List<float>(); var block = new float[16000]; int count;
    while ((count = samples.Read(block, 0, block.Length)) > 0) audio.AddRange(block.Take(count));
    var loading = Stopwatch.StartNew();
    using var factory = await Recognition.LoadModelAsync(args[1], default);
    using var processor = Recognition.CreateProcessor(factory, args.Contains("ko") ? "ko" : "en");
    Console.WriteLine($"BACKEND={RuntimeOptions.LoadedLibrary}; LOAD={loading.Elapsed.TotalSeconds:F2}s");
    var chunks = args.Contains("chunks");
    var chunk = chunks ? 32000 : audio.Count;
    for (var offset = 0; offset < audio.Count; offset += chunk)
    {
        var input = audio.Skip(offset).Take(chunk).ToArray();
        var watch = Stopwatch.StartNew();
        await foreach (var segment in processor.ProcessAsync(input)) Console.WriteLine("TEXT " + segment.Text.Trim());
        Console.WriteLine($"AUDIO={input.Length / 16000.0:F2}s; PROCESS={watch.Elapsed.TotalSeconds:F2}s; RTF={watch.Elapsed.TotalSeconds / (input.Length / 16000.0):F3}");
    }
    return;
}

Check(ModelStore.Models.Select(m => m.FileName).Distinct().Count() == 4, "four distinct models");
Check(ModelStore.Models.All(m => m.Bytes > 0 && m.Sha256.Length == 64), "official sizes and hashes present");
using (var canceled = new CancellationTokenSource())
{
    canceled.Cancel();
    try { using var unexpected = await Recognition.LoadModelAsync("missing.bin", canceled.Token); throw new Exception("Cancellation ignored"); }
    catch (OperationCanceledException) { Console.WriteLine("PASS loading honors cancellation"); }
    var model = ModelStore.Models[0];
    var target = ModelStore.GetPath(model);
    Directory.CreateDirectory(ModelStore.DirectoryPath);
    // The checks use their own output directory, never the app's installed models.
    if (File.Exists(target)) throw new Exception("Test directory contains a model; run checks in a fresh output folder.");
    await File.WriteAllTextAsync(target, "existing file");
    try
    {
        Check(!ModelStore.IsInstalled(model), "partial model not marked installed");
        try { await ModelStore.DownloadAsync(model, new Progress<double>(), canceled.Token); throw new Exception("Download ignored cancellation"); }
        catch (OperationCanceledException) { }
        Check(await File.ReadAllTextAsync(target) == "existing file", "canceled download preserves previous file");
        Check(!Directory.EnumerateFiles(ModelStore.DirectoryPath, "*.part").Any(), "canceled download leaves no partial file");
        ModelStore.SaveSelection(target);
        Check(ModelStore.LoadSelection() == target, "selection survives reload");
        ModelStore.SaveSelection(null);
    }
    finally { File.Delete(target); }
}
Console.WriteLine("All checks passed.");
