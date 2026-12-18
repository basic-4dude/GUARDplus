using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using GUARD_plus.Models;

namespace GUARD_plus.Services;

/// <summary>
/// GUARD+ FileSafetyAI: 40-feature multinomial logistic regression classifier
/// trained on Windows updates, DriverStore vs extracted driver setups, shader/dev caches,
/// Store/SystemApps, and Windows Installer packages, with live in-app retraining.
/// </summary>
public sealed class FileSafetyAI
{
    public sealed class ModelWeights
    {
        public string model_type { get; set; } = "multinomial_logistic_regression";
        public string version { get; set; } = "2.0";
        public string[] classes { get; set; } = ["SafeToDelete", "CautionReview", "ProtectedKeep"];
        public string[] features { get; set; } = [];
        public double[][] weights { get; set; } = [];
        public double[] bias { get; set; } = [];
        public double validation_accuracy { get; set; }
        public int training_samples { get; set; }
        public int custom_sample_count { get; set; }
        public DateTime? last_trained_utc { get; set; }
    }

    private sealed class CurriculumProto
    {
        public double[] x { get; set; } = [];
        public int y { get; set; }
        public double weight { get; set; } = 1.0;
    }

    public sealed class FeedbackRecord
    {
        public required string FullPath { get; set; }
        public int Label { get; set; }
        public double[] Features { get; set; } = [];
        public DateTime AddedUtc { get; set; }
    }

    public sealed record TrainResult(
        double ValidationAccuracy,
        int TotalSamples,
        int CustomSamples,
        int Epochs,
        long ElapsedMs);

    private static readonly string SystemDriveLower =
        (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").ToLowerInvariant();

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GUARD_plus");

    private static readonly string CustomModelPath = Path.Combine(AppDataDir, "custom_ai_model.json");
    private static readonly string FeedbackLogPath = Path.Combine(AppDataDir, "training_feedback.jsonl");

    private ModelWeights _model;
    private readonly List<CurriculumProto> _baseCurriculum;
    private readonly Dictionary<string, FeedbackRecord> _feedbackByPath = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TempLogExts = new(StringComparer.OrdinalIgnoreCase)
        { ".tmp", ".log", ".etl", ".bak", ".old", ".dmp", ".mdmp", ".chk" };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".cab", ".7z", ".rar", ".tar" };

    private static readonly HashSet<string> ExecExts = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".sys", ".ocx", ".winmd", ".inf", ".cat" };

    private static readonly HashSet<string> ShaderExts = new(StringComparer.OrdinalIgnoreCase)
        { ".bin", ".toc", ".idx", ".nvph", ".ushaderbytecode", ".pf" };

    private static readonly HashSet<string> DocExts = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".docx", ".xlsx", ".pptx", ".jpg", ".jpeg", ".png", ".mp4", ".mkv", ".py", ".cs", ".json", ".txt" };

    private static readonly string[] UpdateKeywords =
        ["setup", "update", "installer", "download", "patch", "telemetry", "old", "bak", "dump", "cache", "winget"];

    private static readonly string[] DriverKeywords =
        ["nvidia", "amd", "intel", "realtek", "driver", "display", "audio", "chipset", "inf"];

    private static readonly string[] SystemKeywords =
        ["kernel", "ntoskrnl", "winload", "registry", "hive", "manifest", "assembly"];

    public double ValidationAccuracy => _model.validation_accuracy;
    public int CustomSampleCount => _feedbackByPath.Count;
    public bool IsCustomModel => _model.custom_sample_count > 0 || File.Exists(CustomModelPath);

    public string ModelSummaryBadge => IsCustomModel
        ? $"FileSafetyAI (Custom Trained) • 40 Features • {ValidationAccuracy:P1} Acc • {_feedbackByPath.Count} taught"
        : $"FileSafetyAI • 40 Features • {ValidationAccuracy:P1} Val Acc • Updates, Drivers & Apps";

    public FileSafetyAI()
    {
        _baseCurriculum = LoadEmbeddedJson<List<CurriculumProto>>("base_curriculum.json", "GUARD_plus.Assets.base_curriculum.json")
            ?? [];

        LoadFeedbackLog();

        ModelWeights? loaded = null;
        if (File.Exists(CustomModelPath))
        {
            try
            {
                loaded = JsonSerializer.Deserialize<ModelWeights>(File.ReadAllText(CustomModelPath));
            }
            catch { loaded = null; }
        }

        _model = loaded
            ?? LoadEmbeddedJson<ModelWeights>("ai_model_weights.json", "GUARD_plus.Assets.ai_model_weights.json")
            ?? throw new InvalidOperationException("Embedded AI weights not found.");
    }

    private static T? LoadEmbeddedJson<T>(params string[] resourceNames)
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in resourceNames)
        {
            using Stream? stream = asm.GetManifestResourceStream(name);
            if (stream != null)
                return JsonSerializer.Deserialize<T>(stream);
        }
        return default;
    }

    private void LoadFeedbackLog()
    {
        _feedbackByPath.Clear();
        if (!File.Exists(FeedbackLogPath)) return;
        try
        {
            foreach (var line in File.ReadAllLines(FeedbackLogPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var rec = JsonSerializer.Deserialize<FeedbackRecord>(line);
                if (rec != null && rec.Features.Length == 40)
                    _feedbackByPath[rec.FullPath] = rec;
            }
        }
        catch { }
    }

    private void SaveFeedbackLog()
    {
        Directory.CreateDirectory(AppDataDir);
        var lines = _feedbackByPath.Values
            .OrderBy(r => r.AddedUtc)
            .Select(r => JsonSerializer.Serialize(r));
        File.WriteAllLines(FeedbackLogPath, lines);
    }

    public bool IsHardProtectedPath(string fullPath)
    {
        string lower = fullPath.ToLowerInvariant();
        return lower.Contains(@"\system32\driverstore") ||
               lower.Contains(@"\package cache") ||
               lower.Contains(@"\windows\winsxs") ||
               lower.Contains(@"\windows\system32") ||
               lower.Contains(@"\windows\syswow64");
    }

    public void AddFeedbackSample(CleanupCandidate item, SafetyCategory targetLabel)
    {
        double[] features = ExtractFeatures(
            item.FullPath,
            item.SizeBytes,
            item.LastWriteTimeUtc == default ? DateTime.UtcNow.AddDays(-7) : item.LastWriteTimeUtc,
            item.IsLocked,
            item.IsMsiReferenced,
            item.IsMsiOrphaned);

        SaveFeedbackRecord(item.FullPath, features, targetLabel);
    }

    public void AddFeedbackPath(string fullPath, SafetyCategory targetLabel)
    {
        long size = 0;
        DateTime mtime = DateTime.UtcNow.AddDays(-14);
        try
        {
            if (File.Exists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                size = fi.Length;
                mtime = fi.LastWriteTimeUtc;
            }
        }
        catch { }

        SaveFeedbackRecord(fullPath, ExtractFeatures(fullPath, size, mtime, false, false, false), targetLabel);
    }

    private void SaveFeedbackRecord(string fullPath, double[] features, SafetyCategory targetLabel)
    {
        _feedbackByPath[fullPath] = new FeedbackRecord
        {
            FullPath = fullPath,
            Label = (int)targetLabel,
            Features = features,
            AddedUtc = DateTime.UtcNow
        };
        SaveFeedbackLog();
    }

    public TrainResult TrainModel()
    {
        var sw = Stopwatch.StartNew();
        const int nClasses = 3;
        const int nFeatures = 40;

        var rng = new Random(42 + _feedbackByPath.Count);
        var samples = new List<(double[] x, int y)>();

        foreach (var proto in _baseCurriculum)
        {
            if (proto.x.Length != nFeatures) continue;
            int count = Math.Max(4, (int)Math.Round(proto.weight * 20));
            for (int i = 0; i < count; i++)
            {
                var v = (double[])proto.x.Clone();
                foreach (int idx in new[] { 31, 32, 33 })
                {
                    if (v[idx] > 0)
                        v[idx] = Math.Clamp(v[idx] + (rng.NextDouble() * 0.14 - 0.07), 0.0, 1.0);
                }
                samples.Add((v, proto.y));
            }
        }

        foreach (var rec in _feedbackByPath.Values)
        {
            for (int i = 0; i < 45; i++)
            {
                var v = (double[])rec.Features.Clone();
                foreach (int idx in new[] { 31, 33 })
                {
                    if (v[idx] > 0)
                        v[idx] = Math.Clamp(v[idx] + (rng.NextDouble() * 0.06 - 0.03), 0.0, 1.0);
                }
                samples.Add((v, rec.Label));
            }
        }

        for (int i = samples.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (samples[i], samples[j]) = (samples[j], samples[i]);
        }

        int split = Math.Max(1, (int)(samples.Count * 0.8));
        var trainSet = samples.Take(split).ToList();
        var valSet = samples.Skip(split).ToList();
        if (valSet.Count == 0) valSet = trainSet;

        var W = new double[nClasses][];
        for (int c = 0; c < nClasses; c++) W[c] = new double[nFeatures];
        var b = new double[nClasses];

        const int epochs = 450;
        const double lr = 0.40;
        const double reg = 8e-4;
        var probs = new double[nClasses];

        for (int ep = 0; ep < epochs; ep++)
        {
            var gradW = new double[nClasses, nFeatures];
            var gradB = new double[nClasses];

            foreach (var (x, y) in trainSet)
            {
                Softmax(W, b, x, probs);
                for (int c = 0; c < nClasses; c++)
                {
                    double err = probs[c] - (c == y ? 1.0 : 0.0);
                    gradB[c] += err;
                    for (int f = 0; f < nFeatures; f++)
                    {
                        if (x[f] != 0.0)
                            gradW[c, f] += err * x[f];
                    }
                }
            }

            double invN = 1.0 / trainSet.Count;
            for (int c = 0; c < nClasses; c++)
            {
                b[c] -= lr * (gradB[c] * invN);
                for (int f = 0; f < nFeatures; f++)
                    W[c][f] -= lr * (gradW[c, f] * invN + reg * W[c][f]);
            }
        }

        int correct = 0;
        foreach (var (x, y) in valSet)
        {
            Softmax(W, b, x, probs);
            int pred = ArgMax(probs);
            if (pred == y) correct++;
        }

        double valAcc = valSet.Count > 0 ? (double)correct / valSet.Count : 1.0;

        var updated = new ModelWeights
        {
            model_type = "multinomial_logistic_regression",
            version = "2.0",
            classes = ["SafeToDelete", "CautionReview", "ProtectedKeep"],
            features = _model.features,
            weights = W,
            bias = b,
            validation_accuracy = Math.Round(valAcc, 4),
            training_samples = samples.Count,
            custom_sample_count = _feedbackByPath.Count,
            last_trained_utc = DateTime.UtcNow
        };

        Directory.CreateDirectory(AppDataDir);
        File.WriteAllText(CustomModelPath, JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
        _model = updated;

        sw.Stop();
        return new TrainResult(valAcc, samples.Count, _feedbackByPath.Count, epochs, sw.ElapsedMilliseconds);
    }

    public void ResetToBuiltIn()
    {
        _feedbackByPath.Clear();
        try { if (File.Exists(CustomModelPath)) File.Delete(CustomModelPath); } catch { }
        try { if (File.Exists(FeedbackLogPath)) File.Delete(FeedbackLogPath); } catch { }

        _model = LoadEmbeddedJson<ModelWeights>("ai_model_weights.json", "GUARD_plus.Assets.ai_model_weights.json")
            ?? throw new InvalidOperationException("Embedded AI weights not found.");
    }

    public double[] ExtractFeatures(
        string fullPath,
        long sizeBytes,
        DateTime lastWriteUtc,
        bool isLocked,
        bool isMsiReferenced,
        bool isMsiOrphaned)
    {
        string lower = fullPath.ToLowerInvariant();
        string ext = Path.GetExtension(lower);
        string name = Path.GetFileName(lower);
        double ageDays = Math.Max(0.0, (DateTime.UtcNow - lastWriteUtc).TotalDays);

        var x = new double[40];
        bool inDriverStore = lower.Contains(@"\system32\driverstore");
        bool inShaderCache = lower.Contains("d3dscache") || lower.Contains("dxcache") ||
                             lower.Contains("glcache") || lower.Contains("gpucache") ||
                             lower.Contains("shadercache");

        x[0] = (lower.Contains(@"\appdata\local\temp") || lower.Contains(@"\temp\")) ? 1.0 : 0.0;
        x[1] = lower.Contains(@"\windows\temp") ? 1.0 : 0.0;
        x[2] = (lower.Contains(@"\temp\winget") || lower.Contains(@"\winget\")) ? 1.0 : 0.0;
        x[3] = (lower.Contains(@"\crashdumps") || lower.Contains(@"\minidump") || lower.Contains(@"\wer\") || lower.Contains(@"\livekernelreports")) ? 1.0 : 0.0;
        x[4] = (lower.Contains("squirreltemp") || lower.Contains("vscode-stable") || lower.Contains("inno") || lower.Contains("updater")) ? 1.0 : 0.0;
        x[5] = lower.Contains(@"\softwaredistribution\download") ? 1.0 : 0.0;
        x[6] = lower.Contains(@"\deliveryoptimization") ? 1.0 : 0.0;
        x[7] = (lower.Contains(@"\windows\logs\cbs") || lower.Contains(@"\windows\logs\dism") || lower.Contains(@"\windows\panther") || lower.Contains(@"\windows\logs\")) ? 1.0 : 0.0;
        x[8] = inShaderCache ? 1.0 : 0.0;
        x[9] = (!inShaderCache && (lower.Contains("inetcache") || lower.Contains("code cache") || lower.Contains(@"pip\cache") || lower.Contains("npm-cache") || lower.Contains("nuget") || lower.Contains(@"\cache\"))) ? 1.0 : 0.0;
        x[10] = (!inDriverStore && (
            lower.StartsWith(SystemDriveLower + @"nvidia\", StringComparison.Ordinal) ||
            lower.StartsWith(SystemDriveLower + @"amd\", StringComparison.Ordinal) ||
            lower.StartsWith(SystemDriveLower + @"intel\", StringComparison.Ordinal) ||
            lower.Contains(@"nvidia corporation\downloader") ||
            lower.Contains(@"\dell\drivers"))) ? 1.0 : 0.0;
        x[11] = inDriverStore ? 1.0 : 0.0;
        x[12] = lower.Contains(@"\windows\prefetch") ? 1.0 : 0.0;
        x[13] = lower.Contains(@"\windows\installer") ? 1.0 : 0.0;
        x[14] = lower.Contains("$patchcache$") ? 1.0 : 0.0;
        x[15] = lower.Contains(@"\programdata\package cache") ? 1.0 : 0.0;
        x[16] = lower.Contains(@"\windows\winsxs") ? 1.0 : 0.0;
        x[17] = (lower.Contains(@"\windows\system32") || lower.Contains(@"\windows\syswow64") || lower.Contains(@"\boot\") || lower.Contains(@"\recovery\")) ? 1.0 : 0.0;
        x[18] = (lower.Contains(@"\windowsapps") || lower.Contains(@"\systemapps") || lower.Contains(@"\appdata\local\packages")) ? 1.0 : 0.0;
        x[19] = lower.Contains(@"\program files") ? 1.0 : 0.0;
        x[20] = (lower.Contains(@"\documents\") || lower.Contains(@"\desktop\") || lower.Contains(@"\pictures\") || lower.Contains(@"\videos\") || lower.Contains(@"\music\")) ? 1.0 : 0.0;
        x[21] = lower.Contains(@"\downloads\") ? 1.0 : 0.0;
        x[22] = TempLogExts.Contains(ext) ? 1.0 : 0.0;
        x[23] = ArchiveExts.Contains(ext) ? 1.0 : 0.0;
        x[24] = ext == ".msp" ? 1.0 : 0.0;
        x[25] = ext == ".msi" ? 1.0 : 0.0;
        x[26] = ExecExts.Contains(ext) ? 1.0 : 0.0;
        x[27] = ShaderExts.Contains(ext) ? 1.0 : 0.0;
        x[28] = DocExts.Contains(ext) ? 1.0 : 0.0;
        x[29] = isMsiReferenced ? 1.0 : 0.0;
        x[30] = isMsiOrphaned ? 1.0 : 0.0;
        x[31] = ageDays >= 7.0 ? 1.0 : Math.Min(1.0, ageDays / 7.0);
        x[32] = ageDays >= 30.0 ? 1.0 : 0.0;
        x[33] = Math.Min(1.0, Math.Log10(Math.Max(0, sizeBytes) + 1.0) / 9.0);
        x[34] = isLocked ? 1.0 : 0.0;
        x[35] = UpdateKeywords.Any(k => name.Contains(k, StringComparison.Ordinal)) ? 1.0 : 0.0;
        x[36] = DriverKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)) ? 1.0 : 0.0;
        x[37] = SystemKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)) ? 1.0 : 0.0;
        x[38] = sizeBytes == 0 ? 1.0 : 0.0;
        x[39] = (lower.Contains(@"\windows.old") || lower.Contains(@"\$windows.~bt") || lower.Contains(@"\$windows.~ws")) ? 1.0 : 0.0;
        return x;
    }

    public (SafetyCategory safety, double confidencePct, string reason) Classify(
        string fullPath,
        long sizeBytes,
        DateTime lastWriteUtc,
        bool isLocked,
        bool isMsiReferenced,
        bool isMsiOrphaned) =>
        ClassifyDetailed(fullPath, sizeBytes, lastWriteUtc, isLocked, isMsiReferenced, isMsiOrphaned) is var res
            ? (res.safety, res.confidencePct, res.reason)
            : default;

    public (SafetyCategory safety, double confidencePct, string reason, bool isTaught) ClassifyDetailed(
        string fullPath,
        long sizeBytes,
        DateTime lastWriteUtc,
        bool isLocked,
        bool isMsiReferenced,
        bool isMsiOrphaned)
    {
        if (isLocked)
            return (SafetyCategory.ProtectedKeep, 99.9, "Guardrail: File is actively open/locked by a running process", false);

        if (isMsiReferenced)
            return (SafetyCategory.ProtectedKeep, 99.9, "Guardrail: Active package in Windows Installer DB (needed for repair/uninstall)", false);

        if (IsHardProtectedPath(fullPath))
            return (SafetyCategory.ProtectedKeep, 99.9, "Guardrail: Protected OS / DriverStore / Package Cache directory", false);

        double[] x = ExtractFeatures(fullPath, sizeBytes, lastWriteUtc, isLocked, isMsiReferenced, isMsiOrphaned);
        var probs = new double[3];
        Softmax(_model.weights, _model.bias, x, probs);
        int bestIdx = ArgMax(probs);

        var safety = (SafetyCategory)bestIdx;
        double confPct = Math.Round(probs[bestIdx] * 100.0, 1);

        bool taught = _feedbackByPath.TryGetValue(fullPath, out var taughtRec);
        if (taught && taughtRec != null)
        {
            safety = (SafetyCategory)taughtRec.Label;
            return (safety, Math.Max(confPct, 98.0), $"Custom Trained Rule ({safety}) applied from your feedback", true);
        }

        if (safety == SafetyCategory.SafeToDelete && (x[18] > 0 || x[19] > 0 || x[20] > 0))
            safety = SafetyCategory.ProtectedKeep;

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        double ageDays = Math.Max(0.0, (DateTime.UtcNow - lastWriteUtc).TotalDays);
        string reason = BuildReason(x, safety, ext, ageDays);
        return (safety, confPct, reason, false);
    }

    private static void Softmax(double[][] W, double[] b, double[] x, double[] outProbs)
    {
        double maxLogit = double.NegativeInfinity;
        for (int c = 0; c < outProbs.Length; c++)
        {
            double s = b[c];
            var wRow = W[c];
            for (int f = 0; f < x.Length; f++)
            {
                if (x[f] != 0.0) s += wRow[f] * x[f];
            }
            outProbs[c] = s;
            if (s > maxLogit) maxLogit = s;
        }

        double sum = 0;
        for (int c = 0; c < outProbs.Length; c++)
        {
            outProbs[c] = Math.Exp(outProbs[c] - maxLogit);
            sum += outProbs[c];
        }
        for (int c = 0; c < outProbs.Length; c++)
            outProbs[c] /= sum;
    }

    private static int ArgMax(double[] probs)
    {
        int best = 0;
        for (int i = 1; i < probs.Length; i++)
            if (probs[i] > probs[best]) best = i;
        return best;
    }

    private static string BuildReason(double[] x, SafetyCategory safety, string ext, double ageDays)
    {
        if (x[10] > 0) return "AI: Extracted NVIDIA/AMD/Intel/Dell driver setup — already installed in DriverStore";
        if (x[11] > 0) return "AI: Core DriverStore repository file — NEVER delete manually";
        if (x[2] > 0) return "AI: Leftover WinGet download/installer cache in Temp";
        if (x[4] > 0) return "AI: Old app updater / Squirrel / VS Code installer temp";
        if (x[3] > 0) return ageDays < 3 ? "AI: Recent crash/minidump — review before clearing" : "AI: Old crash/WER dump artifact, safe to reclaim";
        if (x[5] > 0) return ageDays < 2 ? "AI: Recent Windows Update cache — review first" : "AI: Old Windows Update download cache, re-downloadable";
        if (x[6] > 0) return "AI: Windows Delivery Optimization P2P cache — safe to reclaim";
        if (x[7] > 0) return "AI: Old Windows CBS/DISM update log";
        if (x[8] > 0) return "AI: Regenerable GPU shader cache (DirectX / NVIDIA)";
        if (x[9] > 0) return "AI: App/package cache (pip/npm/NuGet/browser), rebuildable";
        if (x[12] > 0) return "AI: Windows Prefetch (.pf) cache — OS recreates automatically if cleared";
        if (x[14] > 0) return "AI: Windows Installer $PatchCache$ baseline — review before removing";
        if (x[30] > 0) return $"AI: Orphaned {ext} patch unreferenced in Windows Installer DB";
        if (x[39] > 0) return "AI: Previous Windows upgrade backup folder (Windows.old / $Windows.~BT)";
        if (x[18] > 0) return "AI: Windows Store / SystemApps runtime package — protected";
        if (x[0] > 0 || x[1] > 0) return "AI: Temporary file in Temp folder";
        return safety switch
        {
            SafetyCategory.SafeToDelete => "AI: Classified harmless temporary/update/installer artifact",
            SafetyCategory.CautionReview => "AI: Potentially unused cache or installer — review before deleting",
            _ => "AI: Protected system, driver, app, or user file"
        };
    }
}
