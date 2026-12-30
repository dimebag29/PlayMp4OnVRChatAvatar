using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Debug = UnityEngine.Debug;

public sealed class VQVideoConverterWindow : EditorWindow
{
    private const string ShaderName = "Unlit/VQVideo";
    private const string ToolRoot = "Assets/VQVideo";
    private const int Codewords = 256;
    private const int MaxStages = 16;
    private const int MaxAtlases = 4;
    private const int MaxTextureSize = 16384;
    private const string PythonPrefsKey = "VQVideo.PythonExecutable";
    private const string CudaPrefsKey = "VQVideo.UseCuda";
    private const double EstimatedAssetOverheadBaseBytes = 64.0 * 1024.0;
    private const double EstimatedAudioBitrateBitsPerSecond = 160000.0;
    private const double EstimatedBytesPerAssetOverhead = 768.0;
    private const string DataFolderName = "Data";
    private static readonly Vector2 MinimumWindowSize = new Vector2(660f, 860f);
    private static readonly Vector2 DefaultWindowSize = new Vector2(700f, 900f);

    [Serializable]
    private sealed class FrameQuality
    {
        public float min, p01, median, mean, max;
        public int under30dB, under35dB;
    }

    [Serializable]
    private sealed class VideoInputInfo
    {
        public int width, height;
        public float frameRate;
        public double duration;
        public int audioTrackCount;
        public int pixelAspectNumerator = 1;
        public int pixelAspectDenominator = 1;
    }

    [Serializable]
    private sealed class FfprobeDocument
    {
        public FfprobeStream[] streams;
        public FfprobeFormat format;
    }

    [Serializable]
    private sealed class FfprobeStream
    {
        public string codec_type;
        public int width;
        public int height;
        public string avg_frame_rate;
        public string r_frame_rate;
        public string duration;
        public string sample_aspect_ratio;
    }

    [Serializable]
    private sealed class FfprobeFormat
    {
        public string duration;
    }

    [Serializable]
    private sealed class Metadata
    {
        public string codec;
        public int width, height;
        public float fps, sourceFps;
        public int frameCount, blockSize, gridWidth, gridHeight;
        public int groups, planeColumns, planeRows, tileWidth, tileHeight;
        public int atlasCount, atlasColumns, atlasRows, atlasWidth, atlasHeight, framesPerAtlas;
        public int codewords, stages, samplesPerFrame, trainingSamples, kmeansIterations;
        public float trainingPSNR;
        public float[] scaleR, scaleG, scaleB;
        public FrameQuality frameQuality;
    }

    [SerializeField] private string sourceVideoPath = "";
    [SerializeField] private VideoInputInfo sourceVideoInfo;
    [SerializeField] private string inputVideoInfoMessage = "MP4動画を選択してください。";
    private string pythonPath = "";
    private string pythonDetectionMessage = "";
    private bool useCuda = true;
    private string ffmpegPath = "ffmpeg";
    private string outputRoot = "Assets/VQVideo/Generated";
    private int blockSize = 4;
    private int outputResolutionPercent = 25;
    private float outputFps = 15f;
    private int qualityMode = 0; // 0=Auto, otherwise exact 4/8/12/16 stages
    private int maxPayloadMB = 480;
    private int samplesPerFrame = 512;
    private int kmeansIterations = 24;

    private Process process;
    private readonly ConcurrentQueue<string> outputQueue = new ConcurrentQueue<string>();
    private readonly StringBuilder processLog = new StringBuilder();
    private string tempOutput;
    private string outputAssetFolder;
    private float progress;
    private string phase = "待機中";
    private bool isRunning;
    private string lastOutputAssetFolder = "";
        private Vector2 mainScrollPosition;
    private Vector2 logScrollPosition;

    [MenuItem("Tools/MP4再生Prefab生成")]
    private static void Open()
    {
        VQVideoConverterWindow window = GetWindow<VQVideoConverterWindow>();
        window.titleContent = new GUIContent("MP4再生Prefab生成");
        window.minSize = MinimumWindowSize;
        Rect rect = window.position;
        if (rect.width < DefaultWindowSize.x || rect.height < DefaultWindowSize.y)
        {
            window.position = new Rect(rect.x, rect.y,
                Mathf.Max(rect.width, DefaultWindowSize.x),
                Mathf.Max(rect.height, DefaultWindowSize.y));
        }
        window.Show();
    }

    private void OnEnable()
    {
        minSize = MinimumWindowSize;
        EditorApplication.update += EditorUpdate;
        pythonPath = EditorPrefs.GetString(PythonPrefsKey, "");
        useCuda = EditorPrefs.GetBool(CudaPrefsKey, true);
        if (string.IsNullOrWhiteSpace(pythonPath) || !File.Exists(pythonPath))
            AutoDetectPython(false);
        else
            pythonDetectionMessage = "保存済みのPythonを使用します";
    }

    private void OnDisable()
    {
        EditorApplication.update -= EditorUpdate;
        EditorUtility.ClearProgressBar();
        if (process != null)
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
            try { process.Dispose(); } catch { }
            process = null;
        }
    }

    private void OnGUI()
    {
        float previousLabelWidth = EditorGUIUtility.labelWidth;
        EditorGUIUtility.labelWidth = Mathf.Clamp(position.width * 0.34f, 210f, 260f);
        mainScrollPosition = EditorGUILayout.BeginScrollView(mainScrollPosition);

        using (new EditorGUI.DisabledScope(isRunning))
        {
            DrawInputVideoField();
            if (sourceVideoInfo != null)
                EditorGUILayout.LabelField("動画情報", $"{sourceVideoInfo.width} × {sourceVideoInfo.height}、{sourceVideoInfo.frameRate:F3} fps、{sourceVideoInfo.duration:F2} 秒、音声トラック {sourceVideoInfo.audioTrackCount}");
            else
                EditorGUILayout.LabelField(inputVideoInfoMessage, EditorStyles.miniLabel);

            blockSize = EditorGUILayout.IntPopup("VQブロックサイズ", blockSize,
                new[] { "2 × 2（高精細）", "4 × 4（推奨）", "8 × 8", "16 × 16", "32 × 32" },
                new[] { 2, 4, 8, 16, 32 });

            outputResolutionPercent = EditorGUILayout.IntSlider("出力解像度", outputResolutionPercent, 0, 100);
            if (sourceVideoInfo != null)
            {
                GetOutputDimensions(out int previewWidth, out int previewHeight);
                EditorGUILayout.LabelField(
                    $"出力サイズ：{previewWidth} × {previewHeight} px（入力動画の{outputResolutionPercent}%）",
                    EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.LabelField("入力動画を選択すると出力サイズを表示します。", EditorStyles.miniLabel);
            }

            outputFps = EditorGUILayout.IntSlider("出力FPS（0＝元動画と同じ）", Mathf.RoundToInt(outputFps), 0, 60);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(outputFps <= 0.001f ? "出力FPS：元動画と同じ" : $"出力FPS：{outputFps:F0} fps", EditorStyles.miniLabel);
            if (GUILayout.Button("元動画のFPSを使用", GUILayout.Width(150))) outputFps = 0f;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(5);
            bool nextUseCuda = EditorGUILayout.ToggleLeft(
                new GUIContent("CUDAを使用", "チェックを外すとPyTorchをCPUで実行します。"), useCuda);
            if (nextUseCuda != useCuda)
            {
                useCuda = nextUseCuda;
                EditorPrefs.SetBool(CudaPrefsKey, useCuda);
            }
            EditorGUILayout.Space(2);
            EditorGUILayout.LabelField("画質・データ容量", EditorStyles.boldLabel);
            qualityMode = EditorGUILayout.IntPopup("RVQ品質", qualityMode,
                new[] { "自動（容量上限内で最高品質）", "4段階 (2 bit画素)", "8段階 (4 bit画素)", "12段階 (6 bit画素)", "16段階 (8 bit画素)" },
                new[] { 0, 4, 8, 12, 16 });
            maxPayloadMB = EditorGUILayout.IntSlider("生成データの容量上限（MB）", maxPayloadMB, 100, 480);
            samplesPerFrame = EditorGUILayout.IntSlider("学習サンプル数／フレーム", samplesPerFrame, 64, 1024);
            kmeansIterations = EditorGUILayout.IntSlider("k-means反復回数", kmeansIterations, 8, 32);

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("変換ツール", EditorStyles.boldLabel);
            DrawPythonPathField();
            EditorGUILayout.LabelField(string.IsNullOrEmpty(pythonDetectionMessage) ? "Pythonが見つかりません" : pythonDetectionMessage, EditorStyles.miniLabel);
            DrawPathField("FFmpeg実行ファイル", ref ffmpegPath, "FFmpegを選択", "ffmpeg.exe");
            outputRoot = EditorGUILayout.TextField("出力フォルダー", outputRoot);

            DrawSizeEstimate();
            EditorGUILayout.Space(8);
            using (new EditorGUI.DisabledScope(!CanStart()))
                if (GUILayout.Button("MP4 → 動画再生Prefabを生成", GUILayout.Height(34))) StartConversion();
        }

        // These controls are always present and keep the window's layout stable
        // before, during and after conversion.
        EditorGUILayout.Space(8);
        EditorGUILayout.LabelField("変換の進捗", phase);
        Rect progressRect = GUILayoutUtility.GetRect(1, 20, GUILayout.ExpandWidth(true));
        EditorGUI.ProgressBar(progressRect, progress, $"{progress * 100f:F1}%");
        using (new EditorGUI.DisabledScope(!isRunning))
            if (GUILayout.Button("変換を中止", GUILayout.Height(22))) CancelConversion();

        EditorGUILayout.Space(5);
        EditorGUILayout.LabelField("出力先", string.IsNullOrEmpty(lastOutputAssetFolder) ? outputRoot : lastOutputAssetFolder, EditorStyles.miniLabel);

        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField("ログ", EditorStyles.boldLabel);
        using (var scroll = new EditorGUILayout.ScrollViewScope(logScrollPosition, GUILayout.Height(165)))
        {
            logScrollPosition = scroll.scrollPosition;
            string logText = processLog.Length > 0 ? processLog.ToString() : "変換ログはここに表示されます。";
            EditorGUILayout.TextArea(logText, GUILayout.ExpandHeight(true));
        }

        EditorGUILayout.EndScrollView();
        EditorGUIUtility.labelWidth = previousLabelWidth;
    }

    private void DrawInputVideoField()
    {
        EditorGUILayout.BeginHorizontal();
        string displayPath = string.IsNullOrEmpty(sourceVideoPath) ? "（未選択）" : sourceVideoPath;
        using (new EditorGUI.DisabledScope(true)) EditorGUILayout.TextField("入力MP4", displayPath);
        if (GUILayout.Button("エクスプローラーから選択", GUILayout.Width(172)))
        {
            // The initial browser location is always the Unity project's Assets folder.
            string selected = EditorUtility.OpenFilePanel("MP4動画を選択", Application.dataPath, "mp4");
            if (!string.IsNullOrEmpty(selected))
            {
                sourceVideoPath = Path.GetFullPath(selected);
                sourceVideoInfo = null;
                ProbeSelectedVideo(true);
            }
        }
        EditorGUILayout.EndHorizontal();

        if (!string.IsNullOrEmpty(sourceVideoPath) && sourceVideoInfo == null)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("動画情報を再取得", GUILayout.Width(120))) ProbeSelectedVideo(true);
            EditorGUILayout.EndHorizontal();
        }
    }

    private void ProbeSelectedVideo(bool showError)
    {
        if (string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
        {
            sourceVideoInfo = null;
            inputVideoInfoMessage = "選択したMP4ファイルが見つかりません。";
            if (showError) EditorUtility.DisplayDialog("MP4動画を読み込めません", inputVideoInfoMessage, "OK");
            Repaint();
            return;
        }

        if (TryProbeInputVideo(sourceVideoPath, out VideoInputInfo info, out string error))
        {
            sourceVideoInfo = info;
            inputVideoInfoMessage = "動画情報を取得しました。";
        }
        else
        {
            sourceVideoInfo = null;
            inputVideoInfoMessage = "動画情報を取得できません。FFmpeg／FFprobeの設定を確認してください。";
            if (showError) EditorUtility.DisplayDialog("動画情報を取得できません", error, "OK");
        }
        Repaint();
    }

    private bool TryProbeInputVideo(string inputPath, out VideoInputInfo info, out string error)
    {
        info = null;
        error = "";
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            error = "選択したMP4ファイルが見つかりません。";
            return false;
        }

        string ffprobeExecutable = ResolveFFprobeExecutable(ffmpegPath);
        string args = "-v error -show_entries stream=codec_type,width,height,avg_frame_rate,r_frame_rate,duration,sample_aspect_ratio:format=duration -of json "
            + Quote(Path.GetFullPath(inputPath));
        if (!TryRunExternalProcess(ffprobeExecutable, args, out int exitCode, out string output, out string processError))
        {
            error = "FFprobeを起動できないか、動画情報を読み取れませんでした。\n"
                + "ffprobe.exeをffmpeg.exeと同じフォルダーに置くか、PATHに追加してください。\n\n"
                + FormatProcessError(exitCode, output, processError);
            return false;
        }

        try
        {
            FfprobeDocument document = JsonUtility.FromJson<FfprobeDocument>(output);
            if (document == null || document.streams == null)
                throw new InvalidDataException("FFprobeのJSONにストリーム情報がありません。");

            FfprobeStream video = null;
            int audioCount = 0;
            foreach (FfprobeStream stream in document.streams)
            {
                if (stream == null) continue;
                if (string.Equals(stream.codec_type, "video", StringComparison.OrdinalIgnoreCase) && video == null)
                    video = stream;
                else if (string.Equals(stream.codec_type, "audio", StringComparison.OrdinalIgnoreCase))
                    audioCount++;
            }
            if (video == null || video.width <= 0 || video.height <= 0)
                throw new InvalidDataException("MP4内に有効な映像ストリームがありません。");

            double fps = ParseRational(video.avg_frame_rate);
            if (fps <= 0) fps = ParseRational(video.r_frame_rate);
            if (fps <= 0) throw new InvalidDataException("動画のFPSを取得できませんでした。");

            double duration = ParsePositiveDouble(video.duration);
            if (duration <= 0 && document.format != null) duration = ParsePositiveDouble(document.format.duration);
            if (duration <= 0) throw new InvalidDataException("動画の再生時間を取得できませんでした。");

            int sarNumerator = 1, sarDenominator = 1;
            ParseAspectRatio(video.sample_aspect_ratio, out sarNumerator, out sarDenominator);

            info = new VideoInputInfo
            {
                width = video.width,
                height = video.height,
                frameRate = (float)fps,
                duration = duration,
                audioTrackCount = audioCount,
                pixelAspectNumerator = sarNumerator,
                pixelAspectDenominator = sarDenominator
            };
            return true;
        }
        catch (Exception ex)
        {
            error = "FFprobeの動画情報を解析できませんでした。\n" + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static string ResolveFFprobeExecutable(string ffmpegExecutable)
    {
        string executableName = Application.platform == RuntimePlatform.WindowsEditor ? "ffprobe.exe" : "ffprobe";
        string configured = (ffmpegExecutable ?? "").Trim().Trim('"');
        string directory = Path.GetDirectoryName(configured);
        if (!string.IsNullOrEmpty(directory))
        {
            string sibling = Path.Combine(directory, executableName);
            if (File.Exists(sibling)) return sibling;
        }
        return executableName;
    }

    private static double ParseRational(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        string[] parts = value.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator)
            && denominator != 0)
            return numerator / denominator;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;
    }

    private static double ParsePositiveDouble(string value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0
            ? parsed : 0;
    }

    private static void ParseAspectRatio(string value, out int numerator, out int denominator)
    {
        numerator = 1;
        denominator = 1;
        if (string.IsNullOrWhiteSpace(value)) return;
        string[] parts = value.Split(':');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedNumerator)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDenominator)
            && parsedNumerator > 0 && parsedDenominator > 0)
        {
            numerator = parsedNumerator;
            denominator = parsedDenominator;
        }
    }

    private void GetOutputDimensions(out int width, out int height)
    {
        if (sourceVideoInfo == null)
        {
            width = blockSize;
            height = blockSize;
            return;
        }

        width = ScaleDimensionToBlock(sourceVideoInfo.width);
        height = ScaleDimensionToBlock(sourceVideoInfo.height);
    }

    private int ScaleDimensionToBlock(int sourceDimension)
    {
        int maxAligned = Mathf.Max(blockSize, (sourceDimension / blockSize) * blockSize);
        float scale = Mathf.Clamp01(outputResolutionPercent / 100f);
        float requested = sourceDimension * scale;
        int aligned = Mathf.RoundToInt(requested / blockSize) * blockSize;
        // 0% means the minimum valid encoder size (one block), not a zero-sized frame.
        return Mathf.Clamp(aligned, blockSize, maxAligned);
    }

    private int GetSelectedStages()
    {
        if (qualityMode != 0) return qualityMode;
        if (sourceVideoInfo == null || sourceVideoInfo.frameRate <= 0 || sourceVideoInfo.duration <= 0) return 4;
        GetOutputDimensions(out int outputWidth, out int outputHeight);
        double fps = outputFps <= 0.001f ? sourceVideoInfo.frameRate : outputFps;
        double frames = Math.Ceiling(sourceVideoInfo.duration * fps);
        double gw = outputWidth / (double)blockSize;
        double gh = outputHeight / (double)blockSize;
        foreach (int stages in new[] { 16, 12, 8, 4 })
        {
            double bytes = EstimateBytes(frames, gw, gh, stages, blockSize, sourceVideoInfo.duration, sourceVideoInfo.audioTrackCount > 0);
            if (bytes <= maxPayloadMB * 1000000.0) return stages;
        }
        return 4;
    }

    private static double EstimateBytes(double frames, double gridW, double gridH, int stages, int block, double durationSeconds, bool includeAudio)
    {
        int groups = stages / 4;
        double tileW = gridW * (groups == 1 ? 1 : 2);
        double tileH = gridH * (groups <= 2 ? 1 : 2);
        double maxCols = Math.Floor(MaxTextureSize / tileW);
        double maxRows = Math.Floor(MaxTextureSize / tileH);
        if (maxCols < 1 || maxRows < 1) return double.PositiveInfinity;
        double capacity = maxCols * maxRows;
        double atlasCount = Math.Ceiling(frames / capacity);
        double framesPerAtlasTarget = Math.Ceiling(frames / atlasCount);
        double cols = Math.Min(maxCols, Math.Max(1.0, Math.Ceiling(Math.Sqrt(framesPerAtlasTarget * tileH / tileW))));
        double rows = Math.Ceiling(framesPerAtlasTarget / cols);
        if (rows > maxRows) { cols = maxCols; rows = Math.Ceiling(framesPerAtlasTarget / cols); }

        // The encoder stores one RGBA32 payload for each index-atlas pixel and
        // one RGBA32 payload for each codebook pixel. Count each payload once;
        // do not apply the former 2x multiplier.
        double atlasRawBytes = atlasCount * cols * tileW * rows * tileH * 4.0;
        double codebookRawBytes = stages * 256.0 * block * block * 4.0;
        double textureAssetBytes = atlasRawBytes + codebookRawBytes;

        // Approximate metadata, material and .meta overhead. Per-frame CSV
        // diagnostics are no longer generated in v0.6.5.
        double auxiliaryBytes = EstimatedAssetOverheadBaseBytes
            + (atlasCount + groups + 2.0) * EstimatedBytesPerAssetOverhead;
        double estimatedAudioBytes = includeAudio
            ? Math.Max(0.0, durationSeconds) * EstimatedAudioBitrateBitsPerSecond / 8.0
            : 0.0;
        return textureAssetBytes + auxiliaryBytes + estimatedAudioBytes;
    }

    private void DrawSizeEstimate()
    {
        EditorGUILayout.Space(5);
        EditorGUILayout.LabelField("変換後の予想容量", EditorStyles.boldLabel);
        if (sourceVideoInfo == null || sourceVideoInfo.duration <= 0 || sourceVideoInfo.frameRate <= 0)
        {
            EditorGUILayout.LabelField("動画を選択すると予想容量を表示します。", EditorStyles.miniLabel);
            return;
        }

        GetOutputDimensions(out int outputWidth, out int outputHeight);
        double fps = outputFps <= 0.001f ? sourceVideoInfo.frameRate : outputFps;
        double frames = Math.Ceiling(sourceVideoInfo.duration * fps);
        double gridW = outputWidth / (double)blockSize;
        double gridH = outputHeight / (double)blockSize;
        int stages = GetSelectedStages();
        double bytes = EstimateBytes(frames, gridW, gridH, stages, blockSize, sourceVideoInfo.duration, sourceVideoInfo.audioTrackCount > 0);
        double bitRate = stages * 8.0 / (blockSize * blockSize);
        EditorGUILayout.LabelField($"約 {FormatBytes(bytes)}　・　{frames:N0} フレーム　・　{stages} 段階　・　{bitRate:F2} bit/画素");
        EditorGUILayout.LabelField("IndexAtlas・コードブックのRGBAデータを各1回だけ計上し、音声・Prefab等の付帯分を加えた概算です。", EditorStyles.miniLabel);
        EditorGUILayout.LabelField($"品質設定：{(qualityMode == 0 ? "自動" : "手動指定")} ／ RVQ {stages} 段階", EditorStyles.miniLabel);
        if (bytes > maxPayloadMB * 1000000.0)
            EditorGUILayout.HelpBox("予想容量が設定した上限を超えています。解像度・FPS・品質を下げるか、容量上限を増やしてください。", MessageType.Error);
        else if (bytes > maxPayloadMB * 900000.0)
            EditorGUILayout.HelpBox("予想容量が設定上限に近づいています。UnityやVRChat側の追加データ用に余裕を確保してください。", MessageType.Warning);
    }

    private void DrawPythonPathField()
    {
        EditorGUILayout.BeginHorizontal();
        string edited = EditorGUILayout.TextField("Python実行ファイル", pythonPath);
        if (!string.Equals(edited, pythonPath, StringComparison.Ordinal))
        {
            pythonPath = edited;
            EditorPrefs.SetString(PythonPrefsKey, pythonPath);
            pythonDetectionMessage = "Pythonの場所を保存しました";
        }
        if (GUILayout.Button("自動検出", GUILayout.Width(76))) AutoDetectPython(true);
        if (GUILayout.Button("...", GUILayout.Width(28)))
        {
            string selected = EditorUtility.OpenFilePanel("Pythonを選択", string.IsNullOrEmpty(pythonPath) ? "" : Path.GetDirectoryName(pythonPath), "python.exe");
            if (!string.IsNullOrEmpty(selected))
            {
                pythonPath = selected;
                EditorPrefs.SetString(PythonPrefsKey, pythonPath);
                pythonDetectionMessage = "Pythonの場所を保存しました";
            }
        }
        EditorGUILayout.EndHorizontal();
    }

    private void AutoDetectPython(bool showDialog)
    {
        string detected = DetectPythonExecutable();
        if (!string.IsNullOrEmpty(detected))
        {
            pythonPath = detected;
            EditorPrefs.SetString(PythonPrefsKey, pythonPath);
            pythonDetectionMessage = "Pythonを自動検出して保存しました";
            if (showDialog) EditorUtility.DisplayDialog("VQ Video", "Pythonを検出しました：\n" + pythonPath, "OK");
        }
        else
        {
            pythonDetectionMessage = "Pythonが見つかりません。Python 3.10以降をインストールしてPATHに追加するか、実行ファイルを指定してください。";
            if (showDialog) EditorUtility.DisplayDialog("VQ Video", pythonDetectionMessage, "OK");
        }
        Repaint();
    }

    private static string DetectPythonExecutable()
    {
        var candidates = new List<string>();
        string saved = EditorPrefs.GetString(PythonPrefsKey, "");
        if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved)) candidates.Add(saved);

        string pathValue = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathValue.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            string[] names = Application.platform == RuntimePlatform.WindowsEditor
                ? new[] { "python.exe", "python3.exe" }
                : new[] { "python3", "python" };
            foreach (string name in names)
            {
                string candidate = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(candidate) && !candidate.Contains("WindowsApps")) candidates.Add(candidate);
            }
        }

        if (Application.platform == RuntimePlatform.WindowsEditor)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            AddPythonInstallCandidates(candidates, Path.Combine(local, "Programs", "Python"));
            AddPythonInstallCandidates(candidates, programFiles);
            if (!string.IsNullOrEmpty(programFilesX86)) AddPythonInstallCandidates(candidates, programFilesX86);
        }
        else
        {
            foreach (string candidate in new[] { "/opt/homebrew/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3" })
                if (File.Exists(candidate)) candidates.Add(candidate);
        }

        foreach (string candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        return "";
    }

    private static void AddPythonInstallCandidates(List<string> candidates, string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
        try
        {
            foreach (string dir in Directory.GetDirectories(root, "Python*"))
            {
                string candidate = Path.Combine(dir, "python.exe");
                if (File.Exists(candidate)) candidates.Add(candidate);
            }
        }
        catch (Exception ex) { Debug.LogWarning("Python auto-detection: " + ex.Message); }
    }

    private static string FormatBytes(double bytes)
    {
        if (double.IsNaN(bytes) || double.IsInfinity(bytes) || bytes < 0) return "計算不可";
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        int unit = 0;
        while (bytes >= 1024.0 && unit < units.Length - 1) { bytes /= 1024.0; unit++; }
        return bytes.ToString(unit == 0 ? "N0" : "N2", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static void DrawPathField(string label, ref string value, string buttonLabel, string fileName)
    {
        EditorGUILayout.BeginHorizontal();
        value = EditorGUILayout.TextField(label, value);
        if (GUILayout.Button("...", GUILayout.Width(28)))
        {
            string selected = EditorUtility.OpenFilePanel(buttonLabel, string.IsNullOrEmpty(value) ? "" : Path.GetDirectoryName(value), fileName);
            if (!string.IsNullOrEmpty(selected)) value = selected;
        }
        EditorGUILayout.EndHorizontal();
    }

    private bool ValidateExternalTools()
    {
        if (string.IsNullOrWhiteSpace(pythonPath) || !File.Exists(pythonPath))
        {
            EditorUtility.DisplayDialog("Pythonを使用できません",
                "Python実行ファイルが指定されていないか、ファイルが見つかりません。\n「Python実行ファイル」を確認するか、自動検出してください。\n\n現在の指定：" + (string.IsNullOrWhiteSpace(pythonPath) ? "（未指定）" : pythonPath), "OK");
            return false;
        }

        string pythonVersionCheck = "import sys; print(sys.version); sys.exit(0 if sys.version_info >= (3, 10) else 43)";
        if (!TryRunExternalProcess(pythonPath, "-c " + Quote(pythonVersionCheck), out int pythonExitCode, out string pythonOutput, out string pythonError))
        {
            EditorUtility.DisplayDialog("Pythonを使用できません",
                "指定されたPythonを起動できないか、対応バージョン（Python 3.10以降）ではありません。\nPython実行ファイルを確認してください。\n\n" + FormatProcessError(pythonExitCode, pythonOutput, pythonError), "OK");
            return false;
        }

        string torchCheck = "import sys, numpy, torch; print('PyTorch ' + torch.__version__); print('NumPy ' + numpy.__version__); ";
        if (useCuda)
            torchCheck += "sys.exit(0 if torch.cuda.is_available() else 42)";
        else
            torchCheck += "print('CPU mode')";

        bool dependenciesValid = true;
        if (!TryRunExternalProcess(pythonPath, "-c " + Quote(torchCheck), out int torchExitCode, out string torchOutput, out string torchError))
        {
            dependenciesValid = false;
            if (useCuda && torchExitCode == 42)
            {
                EditorUtility.DisplayDialog("CUDAを使用できません",
                    "CUDAを使用する設定ですが、PyTorchからCUDA対応GPUを利用できません。\nCUDA対応版PyTorch、NVIDIAドライバー、GPUの状態を確認してください。\nCPUで変換する場合は「CUDAを使用」のチェックを外してください。\n\n" + FormatProcessError(torchExitCode, torchOutput, torchError), "OK");
            }
            else
            {
                EditorUtility.DisplayDialog("PyTorchを使用できません",
                    "指定されたPython環境でPyTorchまたはNumPyを読み込めませんでした。\nPyTorchとNumPyをインストールしたPythonを指定してください。\n\n" + FormatProcessError(torchExitCode, torchOutput, torchError), "OK");
            }
        }

        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            dependenciesValid = false;
            EditorUtility.DisplayDialog("FFmpegを使用できません", "FFmpeg実行ファイルが指定されていません。\n実行ファイルのパス、またはPATHから起動できるコマンド名を指定してください。", "OK");
        }
        else if (!TryRunExternalProcess(ffmpegPath, "-version", out int ffmpegExitCode, out string ffmpegOutput, out string ffmpegError))
        {
            dependenciesValid = false;
            EditorUtility.DisplayDialog("FFmpegを使用できません",
                "FFmpegを起動できませんでした。\n実行ファイルのパス、またはPATHの設定を確認してください。\n\n" + FormatProcessError(ffmpegExitCode, ffmpegOutput, ffmpegError), "OK");
        }

        return dependenciesValid;
    }

    private static bool TryRunExternalProcess(string executable, string arguments,
        out int exitCode, out string output, out string error)
    {
        exitCode = -1;
        output = "";
        error = "";
        try
        {
            using (Process check = new Process())
            {
                check.StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetFullPath(".")
                };
                check.Start();
                Task<string> stdoutTask = check.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = check.StandardError.ReadToEndAsync();
                if (!check.WaitForExit(30000))
                {
                    try { check.Kill(); } catch { }
                    check.WaitForExit();
                    Task.WaitAll(stdoutTask, stderrTask);
                    exitCode = -2;
                    error = "確認処理が30秒以内に終了しませんでした。";
                    return false;
                }
                Task.WaitAll(stdoutTask, stderrTask);
                exitCode = check.ExitCode;
                output = stdoutTask.Result.Trim();
                error = stderrTask.Result.Trim();
                if (exitCode != 0)
                {
                    if (string.IsNullOrEmpty(error)) error = output;
                    return false;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static string FormatProcessError(int exitCode, string output, string error)
    {
        StringBuilder message = new StringBuilder();
        if (exitCode >= 0) message.Append("終了コード：").Append(exitCode).AppendLine();
        else if (exitCode == -2) message.AppendLine("タイムアウトしました。");
        if (!string.IsNullOrWhiteSpace(error)) message.AppendLine(error.Trim());
        if (!string.IsNullOrWhiteSpace(output) && !string.Equals(output.Trim(), error.Trim(), StringComparison.Ordinal))
            message.AppendLine(output.Trim());
        return message.Length > 0 ? message.ToString().Trim() : "詳細情報はありません。";
    }

    private bool CanStart()
    {
        if (sourceVideoInfo == null || sourceVideoInfo.frameRate <= 0 || sourceVideoInfo.duration <= 0
            || string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath)) return false;
        GetOutputDimensions(out int outputWidth, out int outputHeight);
        if (outputWidth < blockSize || outputHeight < blockSize || outputWidth % blockSize != 0 || outputHeight % blockSize != 0) return false;
        double fps = outputFps <= 0.001f ? sourceVideoInfo.frameRate : outputFps;
        double frames = Math.Ceiling(sourceVideoInfo.duration * fps);
        double gw = outputWidth / (double)blockSize;
        double gh = outputHeight / (double)blockSize;
        int groups = GetSelectedStages() / 4;
        double tileW = gw * (groups == 1 ? 1 : 2);
        double tileH = gh * (groups <= 2 ? 1 : 2);
        double capacity = Math.Floor(MaxTextureSize / tileW) * Math.Floor(MaxTextureSize / tileH);
        // The estimated payload may exceed the user's preferred limit; allow generation anyway.
        // Keep only the hard technical constraint: the encoder supports at most MaxAtlases.
        return capacity >= 1 && Math.Ceiling(frames / capacity) <= MaxAtlases;
    }

    private void StartConversion()
    {
        if (!ValidateExternalTools()) return;

        if (string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
        {
            EditorUtility.DisplayDialog("VQ Video", "MP4動画が選択されていないか、ファイルが見つかりません。", "OK");
            return;
        }
        if (!TryProbeInputVideo(sourceVideoPath, out VideoInputInfo probedInfo, out string probeError))
        {
            EditorUtility.DisplayDialog("FFprobeを使用できません", probeError, "OK");
            sourceVideoInfo = null;
            inputVideoInfoMessage = "動画情報を取得できませんでした。FFmpeg／FFprobeの設定を確認してください。";
            Repaint();
            return;
        }
        sourceVideoInfo = probedInfo;
        inputVideoInfoMessage = "動画情報を取得しました。";

        EditorPrefs.SetString(PythonPrefsKey, pythonPath);
        int selectedStages = GetSelectedStages();
        GetOutputDimensions(out int outputWidth, out int outputHeight);
        string safeName = MakeSafeName(Path.GetFileNameWithoutExtension(sourceVideoPath));
        outputAssetFolder = outputRoot.TrimEnd('/', '\\') + "/" + safeName + "_VQ";
        EnsureAssetFolder(outputRoot);
        bool outputExists = AssetDatabase.IsValidFolder(outputAssetFolder);
        if (outputExists)
        {
            if (!EditorUtility.DisplayDialog("出力データの上書き確認", outputAssetFolder + " は既に存在します。既存の動画データとPrefabを更新しますか？", "上書き", "キャンセル")) return;
        }
        string projectRoot = Directory.GetParent(Application.dataPath).FullName;
        string tempRoot = Path.Combine(projectRoot, "Library", "VQVideoTemp");
        tempOutput = Path.Combine(tempRoot, safeName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(tempOutput);

        string encoderScript = Path.GetFullPath(ToolRoot + "/Tools/vq_encode.py");
        if (!File.Exists(encoderScript))
        {
            EditorUtility.DisplayDialog("VQ Video", "エンコーダースクリプトが見つかりません：" + encoderScript, "OK");
            return;
        }

        string args = Quote(encoderScript)
            + " --input " + Quote(Path.GetFullPath(sourceVideoPath))
            + " --output " + Quote(tempOutput)
            + " --ffmpeg " + Quote(ffmpegPath)
            + " --device " + (useCuda ? "cuda" : "cpu")
            + " --width " + outputWidth
            + " --height " + outputHeight
            + " --fps " + outputFps.ToString(CultureInfo.InvariantCulture)
            + " --source-fps " + ((double)sourceVideoInfo.frameRate).ToString(CultureInfo.InvariantCulture)
            + " --block-size " + blockSize
            + " --stages " + selectedStages
            + " --codes " + Codewords
            + " --samples-per-frame " + samplesPerFrame
            + " --max-training-samples 200000"
            + " --kmeans-iterations " + kmeansIterations
            + " --max-atlases " + MaxAtlases
            + " --expected-frames " + Math.Max(1, (int)Math.Ceiling(sourceVideoInfo.duration * (outputFps <= 0.001f ? sourceVideoInfo.frameRate : outputFps)));

        processLog.Clear();
        while (outputQueue.TryDequeue(out _)) { }
        progress = 0;
        lastOutputAssetFolder = "";
        phase = "エンコーダーを起動しています";
        try
        {
            process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = pythonPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Python emits UTF-8. Decode both redirected streams explicitly
                // instead of relying on the Windows/Mono system code page.
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetFullPath(".")
            };
            // Set encoding before Python starts so even startup/import errors use UTF-8.
            process.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            process.StartInfo.EnvironmentVariables["PYTHONUTF8"] = "1";
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputQueue.Enqueue(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) outputQueue.Enqueue("PYERR|" + e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            isRunning = true;
            phase = "動画を変換しています";
        }
        catch (Exception ex)
        {
            isRunning = false;
            Debug.LogException(ex);
            EditorUtility.DisplayDialog("VQ Video", "Pythonを起動できませんでした：" + ex.Message, "OK");
        }
    }

    private void EditorUpdate()
    {
        while (outputQueue.TryDequeue(out string line)) HandleProcessLine(line);
        if (!isRunning || process == null) return;
        Repaint();
        if (isRunning) EditorUtility.DisplayProgressBar("VQ Video変換", phase, progress);
        if (!process.HasExited) return;
        process.WaitForExit();
        int exitCode = process.ExitCode;
        process.Dispose();
        process = null;
        isRunning = false;
        EditorUtility.ClearProgressBar();
        if (exitCode == 0)
        {
            try
            {
                phase = "動画再生PrefabとUnityアセットを作成しています";
                CreateUnityAssets();
                phase = "完了";
                progress = 1f;
                lastOutputAssetFolder = outputAssetFolder;
                string prefabPath = GetPlaybackPrefabAssetPath();
                EditorUtility.DisplayDialog("VQ Video", "動画再生Prefabを生成しました：\n" + prefabPath
                    + "\n\nPrefabをHierarchyに配置して使用してください。", "OK");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                EditorUtility.DisplayDialog("VQ Video", "Unityアセットの生成に失敗しました：\n" + ex.Message, "OK");
                phase = "アセット生成に失敗しました";
            }
        }
        else
        {
            phase = "変換に失敗しました（終了コード " + exitCode + ")";
            EditorUtility.DisplayDialog("VQ Video", "変換に失敗しました。下のログとUnity Consoleを確認してください。", "OK");
        }
        if (!string.IsNullOrEmpty(tempOutput) && Directory.Exists(tempOutput))
        {
            try { Directory.Delete(tempOutput, true); }
            catch (Exception ex) { Debug.LogWarning("Could not remove temp files: " + ex.Message); }
        }
        Repaint();
    }

    private void HandleProcessLine(string line)
    {
        if (line.StartsWith("PROGRESS|", StringComparison.Ordinal))
        {
            string[] parts = line.Split(new[] { '|' }, 5);
            if (parts.Length >= 5
                && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float current)
                && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float total))
            {
                phase = parts[4];
                float fraction = total > 0 ? Mathf.Clamp01(current / total) : 0f;
                switch (parts[1])
                {
                    case "sampling": progress = 0.15f * fraction; break;
                    case "training": progress = 0.15f + 0.30f * fraction; break;
                    case "encoding": progress = 0.45f + 0.50f * fraction; break;
                    default: progress = Mathf.Clamp01(fraction * 0.95f); break;
                }
            }
        }
        else if (line.StartsWith("DONE|", StringComparison.Ordinal))
        {
            progress = 0.95f;
            phase = line.Substring(5);
        }
        else if (line.StartsWith("LOG|", StringComparison.Ordinal)) AppendLog(line.Substring(4));
        else if (line.StartsWith("ERROR|", StringComparison.Ordinal) || line.StartsWith("PYERR|", StringComparison.Ordinal)) AppendLog(line);
        else if (!string.IsNullOrWhiteSpace(line)) AppendLog(line);
    }

    private void AppendLog(string line)
    {
        processLog.AppendLine(line);
        if (processLog.Length > 24000) processLog.Remove(0, processLog.Length - 19000);
    }

    private void CancelConversion()
    {
        if (process != null && !process.HasExited)
        {
            try { process.Kill(); }
            catch (Exception ex) { Debug.LogWarning(ex.Message); }
        }
        isRunning = false;
        phase = "中止しました";
        EditorUtility.ClearProgressBar();
        if (!string.IsNullOrEmpty(tempOutput) && Directory.Exists(tempOutput))
            try { Directory.Delete(tempOutput, true); } catch { }
    }

    private void CreateUnityAssets()
    {
        if (!AssetDatabase.IsValidFolder(outputAssetFolder))
            AssetDatabase.CreateFolder(outputRoot, Path.GetFileName(outputAssetFolder));
        string dataAssetFolder = GetDataAssetFolder();
        EnsureAssetFolder(dataAssetFolder);
        string metadataPath = Path.Combine(tempOutput, "metadata.json");
        if (!File.Exists(metadataPath)) throw new FileNotFoundException("metadata.json not found", metadataPath);
        Metadata meta = JsonUtility.FromJson<Metadata>(File.ReadAllText(metadataPath));
        if (meta == null || meta.frameCount <= 0) throw new InvalidDataException("Invalid metadata.json");
        if (meta.atlasCount < 1 || meta.atlasCount > MaxAtlases) throw new InvalidDataException("Unsupported index atlas count.");
        if (meta.stages != 4 && meta.stages != 8 && meta.stages != 12 && meta.stages != 16) throw new InvalidDataException("Unsupported RVQ stage count.");
        if (meta.groups != meta.stages / 4) throw new InvalidDataException("Invalid codebook group count.");

        Texture2D[] indexAtlases = new Texture2D[meta.atlasCount];
        long atlasBytes = (long)meta.atlasWidth * meta.atlasHeight * 4L;
        if (meta.atlasWidth > MaxTextureSize || meta.atlasHeight > MaxTextureSize) throw new InvalidDataException("Index atlas exceeds the maximum texture dimension.");
        for (int atlasIndex = 0; atlasIndex < meta.atlasCount; atlasIndex++)
        {
            string rawPath = Path.Combine(tempOutput, "index_atlas_" + atlasIndex.ToString("D2") + ".bin");
            if (!File.Exists(rawPath)) throw new FileNotFoundException("Index atlas binary not found", rawPath);
            FileInfo info = new FileInfo(rawPath);
            if (info.Length != atlasBytes) throw new InvalidDataException($"Index atlas {atlasIndex} has {info.Length} bytes; expected {atlasBytes}.");
            byte[] raw = File.ReadAllBytes(rawPath);
            var texture = new Texture2D(meta.atlasWidth, meta.atlasHeight, TextureFormat.RGBA32, false, true)
            {
                name = GetVideoAssetPrefix() + "_IndexAtlas_" + atlasIndex,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };
            texture.LoadRawTextureData(raw);
            texture.Apply(false, true);
            string atlasAssetPath = GetDataAssetPath("IndexAtlas_" + atlasIndex.ToString("D2") + ".asset");
            indexAtlases[atlasIndex] = CreateOrUpdateAsset(texture, atlasAssetPath);
            progress = 0.95f + 0.025f * (atlasIndex + 1) / meta.atlasCount;
            phase = "インデックスアトラスを作成しています";
            EditorUtility.DisplayProgressBar("VQ Video変換", "インデックスアトラスを作成中 " + (atlasIndex + 1) + "/" + meta.atlasCount, progress);
            raw = null;
            GC.Collect();
        }

        Texture2DArray[] codebooks = new Texture2DArray[meta.groups];
        int codewordBytes = meta.blockSize * meta.blockSize * 4;
        for (int group = 0; group < meta.groups; group++)
        {
            var array = new Texture2DArray(meta.blockSize, meta.blockSize, 1024, TextureFormat.RGBA32, false, true)
            {
                name = GetVideoAssetPrefix() + "_Codebook_Group_" + group,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };
            for (int localStage = 0; localStage < 4; localStage++)
            {
                int stage = group * 4 + localStage;
                string rawPath = Path.Combine(tempOutput, "codebook_stage_" + stage.ToString("D2") + ".bin");
                if (!File.Exists(rawPath)) throw new FileNotFoundException("Codebook not found", rawPath);
                byte[] raw = File.ReadAllBytes(rawPath);
                if (raw.Length != codewordBytes * Codewords) throw new InvalidDataException("Invalid codebook size for stage " + stage);
                for (int slice = 0; slice < Codewords; slice++)
                    array.SetPixelData<byte>(raw, 0, localStage * Codewords + slice, slice * codewordBytes);
            }
            array.Apply(false, true);
            string codebookAssetPath = GetDataAssetPath("Codebook_Group_" + group + ".asset");
            codebooks[group] = CreateOrUpdateAsset(array, codebookAssetPath);
            progress = 0.975f + 0.015f * (group + 1) / meta.groups;
            phase = "コードブックを作成しています";
            EditorUtility.DisplayProgressBar("VQ Video変換", "コードブックを作成中 " + (group + 1) + "/" + meta.groups, progress);
        }

        // Remove unused atlas/codebook assets left by a previous conversion with a larger layout.
        for (int i = meta.atlasCount; i < MaxAtlases; i++)
        {
            string staleAtlasPath = GetDataAssetPath("IndexAtlas_" + i.ToString("D2") + ".asset");
            if (AssetDatabase.LoadMainAssetAtPath(staleAtlasPath) != null) AssetDatabase.DeleteAsset(staleAtlasPath);
        }
        for (int i = meta.groups; i < 4; i++)
        {
            string staleCodebookPath = GetDataAssetPath("Codebook_Group_" + i + ".asset");
            if (AssetDatabase.LoadMainAssetAtPath(staleCodebookPath) != null) AssetDatabase.DeleteAsset(staleCodebookPath);
        }

        Shader shader = Shader.Find(ShaderName);
        if (shader == null) throw new InvalidOperationException("Shader not found: " + ShaderName + ". Make sure VQVideo.shader has compiled.");
        string materialPath = GetDataAssetPath("VQVideo_Material.mat");
        Material material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
        bool createMaterial = material == null;
        if (createMaterial) material = new Material(shader) { name = GetVideoAssetPrefix() + "_VQVideo_Material" };
        else material.shader = shader;
        material.name = GetVideoAssetPrefix() + "_VQVideo_Material";
        for (int i = 0; i < MaxAtlases; i++) material.SetTexture("_IndexAtlas" + i, i < indexAtlases.Length ? indexAtlases[i] : indexAtlases[0]);
        for (int i = 0; i < 4; i++) material.SetTexture("_Codebook" + i, i < codebooks.Length ? codebooks[i] : codebooks[0]);
        material.SetFloat("_FrameRate", meta.fps);
        material.SetFloat("_FrameCount", meta.frameCount);
        material.SetFloat("_AtlasColumns", meta.atlasColumns);
        material.SetFloat("_FramesPerAtlas", meta.framesPerAtlas);
        material.SetVector("_GridSize", new Vector4(meta.gridWidth, meta.gridHeight, 0, 0));
        material.SetVector("_AtlasSize", new Vector4(meta.atlasWidth, meta.atlasHeight, 0, 0));
        material.SetFloat("_PlaneColumns", meta.planeColumns);
        material.SetFloat("_PlaneRows", meta.planeRows);
        material.SetFloat("_StageCount", meta.stages);
        for (int stage = 1; stage < MaxStages; stage++)
        {
            // metadata scale arrays contain only the stages actually encoded (4/8/12/16).
            // Shader properties still exist up to MaxStages, so explicitly zero unused stages.
            Vector4 scale = GetStageScale(meta, stage);
            material.SetVector("_StageScale" + stage, scale);
        }
        material.SetFloat("_PlaybackSpeed", 1f);
        material.SetFloat("_StartFrame", 0f);
        material.SetFloat("_FlipY", 0f);
        if (createMaterial) AssetDatabase.CreateAsset(material, materialPath);
        else EditorUtility.SetDirty(material);
        progress = 0.995f;
        phase = "動画再生データとメタデータを保存しています";
        EditorUtility.DisplayProgressBar("VQ Video変換", "動画再生データとメタデータを保存しています", progress);

        File.WriteAllText(GetDataAssetPath("VQVideo_Metadata.json"), File.ReadAllText(metadataPath), Encoding.UTF8);
        phase = "MP4の音声を抽出しています";
        progress = 0.996f;
        EditorUtility.DisplayProgressBar("VQ Video変換", phase, progress);
        AudioClip playbackAudioClip = ExtractAndImportAudioClip(meta);
        GameObject playbackPrefab = CreatePlaybackPrefab(meta, material, extractedAudioClip: playbackAudioClip);

        AssetDatabase.Refresh();
        ValidateDataAssetFileNames(dataAssetFolder);
        AssetDatabase.SaveAssets();
        EditorUtility.ClearProgressBar();
        Selection.activeObject = playbackPrefab != null ? (UnityEngine.Object)playbackPrefab : material;
        EditorGUIUtility.PingObject(Selection.activeObject);
        progress = 1f;
        phase = "仕上げ中";

        long totalBytes = 0;
        foreach (string file in Directory.GetFiles(tempOutput, "*.bin")) totalBytes += new FileInfo(file).Length;
        FrameQuality q = meta.frameQuality;
        AppendLog($"Unityアセット生成完了：{meta.width}×{meta.height}、{meta.fps:F3} fps、{meta.frameCount} フレーム、ブロック={meta.blockSize}、RVQ={meta.stages} 段階、アトラス={meta.atlasCount}、変換元データ={totalBytes / (1024f * 1024f):F1} MiB");
        if (q != null) AppendLog($"フレームPSNR：最小={q.min:F2}、下位1%={q.p01:F2}、平均={q.mean:F2}、中央値={q.median:F2} dB、30 dB未満={q.under30dB} フレーム");
        AppendLog("動画再生Prefab：" + GetPlaybackPrefabAssetPath());
        AppendLog(playbackAudioClip != null ? "MP4音声を抽出し、AudioSourceのPlay On AwakeとVolume=0.8に設定しました。" : "音声トラックがないため、Prefabは映像のみで生成しました。");
        AppendLog("Prefabを非アクティブ／アクティブにすると、映像と音声が先頭から再生されます。ループ境界でもAudioSourceを再起動して同期を取り直します。");
    }

    private static Vector4 GetStageScale(Metadata meta, int stage)
    {
        if (meta == null) throw new ArgumentNullException(nameof(meta));
        if (stage < 0 || stage >= MaxStages) throw new ArgumentOutOfRangeException(nameof(stage));
        if (stage >= meta.stages) return Vector4.zero;
        if (meta.scaleR == null || meta.scaleG == null || meta.scaleB == null
            || meta.scaleR.Length <= stage || meta.scaleG.Length <= stage || meta.scaleB.Length <= stage)
        {
            throw new InvalidDataException(
                $"metadata.jsonのRVQスケール配列が不足しています（stage={stage}, stages={meta.stages}）。"
            );
        }
        return new Vector4(meta.scaleR[stage], meta.scaleG[stage], meta.scaleB[stage], 0f);
    }

    private AudioClip ExtractAndImportAudioClip(Metadata meta)
    {
        string dataAssetFolder = GetDataAssetFolder();
        string audioFileName = GetVideoAssetPrefix() + "_VQVideo_Audio.ogg";
        string tempOgg = Path.Combine(tempOutput, audioFileName);
        string assetAudioPath = dataAssetFolder + "/" + audioFileName;
        string fullAssetAudioPath = Path.GetFullPath(assetAudioPath);
        if (File.Exists(tempOgg)) File.Delete(tempOgg);

        double duration = meta.frameCount / Math.Max(0.000001, meta.fps);
        string args = "-hide_banner -y -i " + Quote(Path.GetFullPath(sourceVideoPath))
            + " -map 0:a:0 -vn -sn -dn -c:a libvorbis -b:a 160k -t "
            + duration.ToString("0.########", CultureInfo.InvariantCulture) + " " + Quote(tempOgg);

        using (var audioProcess = new Process())
        {
            audioProcess.StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetFullPath(".")
            };
            audioProcess.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            audioProcess.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) outputQueue.Enqueue("LOG|FFmpeg音声抽出：" + e.Data); };
            var errorText = new StringBuilder();
            audioProcess.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) errorText.AppendLine(e.Data); };
            try
            {
                audioProcess.Start();
                audioProcess.BeginOutputReadLine();
                audioProcess.BeginErrorReadLine();
                audioProcess.WaitForExit();
                audioProcess.WaitForExit();
                if (audioProcess.ExitCode != 0)
                {
                    string diagnostic = errorText.ToString();
                    if (diagnostic.IndexOf("matches no streams", StringComparison.OrdinalIgnoreCase) >= 0
                        || diagnostic.IndexOf("does not contain any stream", StringComparison.OrdinalIgnoreCase) >= 0
                        || diagnostic.IndexOf("Output file #0 does not contain any stream", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (File.Exists(assetAudioPath)) AssetDatabase.DeleteAsset(assetAudioPath);
                        AppendLog("入力MP4に音声トラックがありません。映像のみのPrefabを生成します。");
                        return null;
                    }
                    throw new InvalidOperationException("FFmpegによる音声抽出に失敗しました。\n" + diagnostic);
                }
            }
            catch (Exception ex)
            {
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException("FFmpegを起動できず、音声を抽出できませんでした：" + ex.Message, ex);
            }
        }

        if (!File.Exists(tempOgg) || new FileInfo(tempOgg).Length == 0)
        {
            if (File.Exists(assetAudioPath)) AssetDatabase.DeleteAsset(assetAudioPath);
            AppendLog("音声データが出力されなかったため、映像のみのPrefabを生成します。");
            return null;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullAssetAudioPath));
        File.Copy(tempOgg, fullAssetAudioPath, true);
        AssetDatabase.ImportAsset(assetAudioPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
        AudioImporter importer = AssetImporter.GetAtPath(assetAudioPath) as AudioImporter;
        if (importer != null)
        {
            AudioImporterSampleSettings sample = importer.defaultSampleSettings;
            sample.loadType = AudioClipLoadType.CompressedInMemory;
            sample.compressionFormat = AudioCompressionFormat.Vorbis;
            sample.quality = 0.75f;
            sample.preloadAudioData = true;
            importer.defaultSampleSettings = sample;
            importer.forceToMono = false;
            importer.SaveAndReimport();
        }
        AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetAudioPath);
        if (clip == null) throw new InvalidOperationException("抽出した音声をUnityのAudioClipとして読み込めませんでした：" + assetAudioPath);
        AppendLog("音声抽出完了：" + clip.length.ToString("F2", CultureInfo.InvariantCulture) + " 秒、" + FormatBytes(new FileInfo(fullAssetAudioPath).Length));
        return clip;
    }

    private GameObject CreatePlaybackPrefab(Metadata meta, Material sourceMaterial, AudioClip extractedAudioClip)
    {
        string dataAssetFolder = GetDataAssetFolder();
        string playbackMaterialName = GetVideoAssetPrefix() + "_VQVideo_PlaybackMaterial";
        string playbackMaterialPath = dataAssetFolder + "/" + playbackMaterialName + ".mat";
        Material playbackMaterial = AssetDatabase.LoadAssetAtPath<Material>(playbackMaterialPath);
        if (playbackMaterial == null)
        {
            playbackMaterial = new Material(sourceMaterial) { name = playbackMaterialName };
            AssetDatabase.CreateAsset(playbackMaterial, playbackMaterialPath);
        }
        else
        {
            EditorUtility.CopySerialized(sourceMaterial, playbackMaterial);
            EditorUtility.SetDirty(playbackMaterial);
        }
        playbackMaterial.SetFloat("_UseExternalPlaybackTime", 1f);
        playbackMaterial.SetFloat("_VQPlaybackTime", 0f);
        playbackMaterial.name = playbackMaterialName;
        EditorUtility.SetDirty(playbackMaterial);

        float fps = Mathf.Max(meta.fps, 0.000001f);
        float duration = meta.frameCount / fps;
        float lastFrameStart = Mathf.Max(0f, (meta.frameCount - 1f) / fps);
        string clipPath = GetDataAssetPath("VQVideo_Playback.anim");
        AnimationClip playbackClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
        bool createPlaybackClip = playbackClip == null;
        if (createPlaybackClip)
        {
            // For a new output folder, build the complete clip before registering it
            // with AssetDatabase. This avoids saving an initially empty .anim asset
            // and ensures all curves are serialized on the first asset creation.
            playbackClip = new AnimationClip
            {
                name = GetVideoAssetPrefix() + "_VQVideo_Playback",
                frameRate = Mathf.Max(meta.fps, 1f),
                legacy = false
            };
        }
        else
        {
            // Preserve the AnimationClip asset GUID so existing prefab references stay valid.
            foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(playbackClip))
                AnimationUtility.SetEditorCurve(playbackClip, binding, null);
            playbackClip.frameRate = Mathf.Max(meta.fps, 1f);
        }
        playbackClip.name = GetVideoAssetPrefix() + "_VQVideo_Playback";

        AnimationCurve playbackTimeCurve = new AnimationCurve(
            new Keyframe(0f, 0f, 1f, 1f),
            new Keyframe(duration, duration, 1f, 1f));
        EditorCurveBinding timeBinding = EditorCurveBinding.FloatCurve("", typeof(Renderer), "material._VQPlaybackTime");
        AnimationUtility.SetEditorCurve(playbackClip, timeBinding, playbackTimeCurve);

        if (extractedAudioClip != null)
        {
            // Toggle AudioSource.enabled at the final video frame. Disabling stops the
            // previous playback; re-enabling at the loop's first frame invokes Play On Awake
            // and restarts audio from zero, preventing cumulative A/V drift.
            float offTime = Mathf.Clamp(lastFrameStart, 0f, duration);
            if (meta.frameCount <= 1) offTime = duration * 0.5f;
            AnimationCurve audioEnabledCurve = new AnimationCurve(
                new Keyframe(0f, 1f),
                new Keyframe(offTime, 0f),
                new Keyframe(duration, 0f));
            for (int i = 0; i < audioEnabledCurve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(audioEnabledCurve, i, AnimationUtility.TangentMode.Constant);
                AnimationUtility.SetKeyRightTangentMode(audioEnabledCurve, i, AnimationUtility.TangentMode.Constant);
            }
            EditorCurveBinding audioEnabledBinding = EditorCurveBinding.FloatCurve("", typeof(AudioSource), "m_Enabled");
            AnimationUtility.SetEditorCurve(playbackClip, audioEnabledBinding, audioEnabledCurve);
        }

        AnimationClipSettings clipSettings = AnimationUtility.GetAnimationClipSettings(playbackClip);
        clipSettings.loopTime = true;
        clipSettings.loopBlend = false;
        AnimationUtility.SetAnimationClipSettings(playbackClip, clipSettings);
        ValidatePlaybackClipCurves(playbackClip, extractedAudioClip != null, "保存前");
        EditorUtility.SetDirty(playbackClip);

        if (createPlaybackClip)
        {
            // Register the clip only after its curves and looping settings are complete.
            AssetDatabase.CreateAsset(playbackClip, clipPath);
        }
        AssetDatabase.SaveAssets();
        playbackClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
        if (playbackClip == null)
            throw new InvalidOperationException("生成したAnimationClipをAssetDatabaseから再読み込みできませんでした：" + clipPath);
        ValidatePlaybackClipCurves(playbackClip, extractedAudioClip != null, "保存後");

        string prefabPath = GetPlaybackPrefabAssetPath();
        string controllerPath = GetDataAssetPath("VQVideo.controller");
        if (AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath) != null)
            AssetDatabase.DeleteAsset(controllerPath);

        GameObject prefabContents = GameObject.CreatePrimitive(PrimitiveType.Quad);
        prefabContents.name = GetVideoAssetPrefix();
        Collider oldCollider = prefabContents.GetComponent<Collider>();
        if (oldCollider != null) UnityEngine.Object.DestroyImmediate(oldCollider);

        // Respect non-square pixel aspect ratios when present in the source MP4.
        int pixelAspectNumerator = Mathf.Max(sourceVideoInfo.pixelAspectNumerator, 1);
        int pixelAspectDenominator = Mathf.Max(sourceVideoInfo.pixelAspectDenominator, 1);
        float aspect = (sourceVideoInfo.width * (float)pixelAspectNumerator)
            / (Mathf.Max(sourceVideoInfo.height, 1) * (float)pixelAspectDenominator);
        prefabContents.transform.localScale = aspect >= 1f
            ? new Vector3(1f, 1f / aspect, 1f)
            : new Vector3(aspect, 1f, 1f);
        TransformUtils.SetConstrainProportions(prefabContents.transform, true);

        MeshRenderer renderer = prefabContents.GetComponent<MeshRenderer>();
        renderer.sharedMaterial = playbackMaterial;

        Type spatialAudioType = FindConcreteSpatialAudioSourceType();

        // Create/configure Unity's AudioSource before adding VRChat's component.
        // VRCSpatialAudioSource has RequireComponent(AudioSource) and expects an existing source.
        AudioSource source = prefabContents.GetComponent<AudioSource>();
        if (extractedAudioClip != null && source == null) source = prefabContents.AddComponent<AudioSource>();
        if (source != null)
        {
            source.clip = extractedAudioClip;
            source.playOnAwake = true;
            source.enabled = true;
            source.loop = true;
            source.volume = 0.8f;
            source.pitch = 1f;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 1f;
            source.maxDistance = 40f;
        }
        else if (extractedAudioClip != null)
        {
            UnityEngine.Object.DestroyImmediate(prefabContents);
            throw new InvalidOperationException("AudioSourceをPrefabに追加できませんでした。");
        }

        if (extractedAudioClip != null)
        {
            if (spatialAudioType == null)
            {
                UnityEngine.Object.DestroyImmediate(prefabContents);
                throw new InvalidOperationException(
                    "VRChat SDKのVRCSpatialAudioSourceが見つかりません。\n"
                    + "VRC SDK WorldsまたはAvatarsを導入し、VRC.SDK3.Components.VRCSpatialAudioSourceが利用可能な状態にしてください。");
            }

            Component spatialAudio = prefabContents.GetComponent(spatialAudioType);
            if (spatialAudio == null)
            {
                try { spatialAudio = prefabContents.AddComponent(spatialAudioType); }
                catch (Exception ex)
                {
                    UnityEngine.Object.DestroyImmediate(prefabContents);
                    throw new InvalidOperationException("VRCSpatialAudioSourceの追加中に例外が発生しました。", ex);
                }
            }
            if (spatialAudio == null || spatialAudio.GetType().IsAbstract)
            {
                UnityEngine.Object.DestroyImmediate(prefabContents);
                throw new InvalidOperationException(
                    "VRChatのVRCSpatialAudioSourceをPrefabに追加できませんでした。\n"
                    + "抽象クラスVRC_SpatialAudioSourceではなく、具象クラスVRC.SDK3.Components.VRCSpatialAudioSourceが必要です。");
            }
            SetSpatialAudioFloat(spatialAudio, "Near", 10f);
            SetSpatialAudioFloat(spatialAudio, "Far", 20f);
            AppendLog("VRC Spatial Audio SourceをPrefabに追加しました（Near=10、Far=20）。");
        }

        Animator animator = prefabContents.GetComponent<Animator>();
        if (animator == null) animator = prefabContents.AddComponent<Animator>();
        animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        animator.enabled = true;
        PropertyInfo keepState = typeof(Animator).GetProperty("keepAnimatorStateOnDisable", BindingFlags.Public | BindingFlags.Instance);
        if (keepState != null && keepState.CanWrite) keepState.SetValue(animator, false, null);

        GameObject savedPrefab = PrefabUtility.SaveAsPrefabAsset(prefabContents, prefabPath);
        UnityEngine.Object.DestroyImmediate(prefabContents);
        if (savedPrefab == null) throw new InvalidOperationException("動画再生Prefabを保存できませんでした：" + prefabPath);

        AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
        if (controller == null) throw new InvalidOperationException("AnimatorControllerを作成できませんでした：" + controllerPath);
        AnimatorStateMachine stateMachine = controller.layers[0].stateMachine;
        AnimatorState state = stateMachine.AddState("動画を再生");
        state.motion = playbackClip;
        state.writeDefaultValues = false;
        state.speed = 1f;
        stateMachine.defaultState = state;

        AssetDatabase.SaveAssets();
        controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
        if (controller == null || controller.layers.Length == 0
            || controller.layers[0].stateMachine.defaultState == null
            || controller.layers[0].stateMachine.defaultState.motion != playbackClip)
        {
            throw new InvalidOperationException("AnimatorControllerに保存済みAnimationClipが正しく割り当てられていません。");
        }
        GameObject loadedContents = PrefabUtility.LoadPrefabContents(prefabPath);
        try
        {
            if (!TransformUtils.GetConstrainProportions(loadedContents.transform))
                throw new InvalidOperationException("PrefabのTransformに比例スケーリング設定を保存できませんでした。");
            Animator prefabAnimator = loadedContents.GetComponent<Animator>();
            if (prefabAnimator == null) throw new InvalidOperationException("PrefabにAnimatorが見つかりません。");
            prefabAnimator.runtimeAnimatorController = controller;
            prefabAnimator.Rebind();
            PrefabUtility.SaveAsPrefabAsset(loadedContents, prefabPath);
        }
        finally { PrefabUtility.UnloadPrefabContents(loadedContents); }

        GameObject verifiedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        Animator verifiedAnimator = verifiedPrefab != null ? verifiedPrefab.GetComponent<Animator>() : null;
        if (verifiedAnimator == null || verifiedAnimator.runtimeAnimatorController != controller)
            throw new InvalidOperationException("生成したPrefabにAnimatorControllerが保存されていません。");

        AppendLog("AnimationClip検証：映像キー=" + AnimationUtility.GetEditorCurve(
            playbackClip, EditorCurveBinding.FloatCurve("", typeof(Renderer), "material._VQPlaybackTime")).length
            + (extractedAudioClip != null ? "、音声同期キー=" + AnimationUtility.GetEditorCurve(
                playbackClip, EditorCurveBinding.FloatCurve("", typeof(AudioSource), "m_Enabled")).length : ""));
        AppendLog("Quad：長辺1.0 m、アスペクト比=" + meta.width + ":" + meta.height + "、動画長=" + duration.ToString("F3", CultureInfo.InvariantCulture) + " 秒、比例スケールON");
        AppendLog("動画再生PrefabにAnimatorとループアニメーションを設定しました。" + (extractedAudioClip != null
            ? "最終フレームでAudioSourceを無効化し、次の先頭フレームで再有効化して音声を再同期します。"
            : "音声トラックがないため映像のみです。"));
        AppendLog("AnimatorのWrite Defaults：OFF");
        return AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
    }

    private static void ValidatePlaybackClipCurves(AnimationClip clip, bool hasAudio, string phaseName)
    {
        if (clip == null) throw new ArgumentNullException(nameof(clip));

        EditorCurveBinding timeBinding = EditorCurveBinding.FloatCurve(
            "", typeof(Renderer), "material._VQPlaybackTime");
        AnimationCurve timeCurve = AnimationUtility.GetEditorCurve(clip, timeBinding);
        if (timeCurve == null || timeCurve.length < 2)
        {
            throw new InvalidOperationException(
                $"AnimationClipの映像再生キーが{phaseName}に確認できません。"
                + "Renderer.material._VQPlaybackTimeのキーが2個以上必要です。");
        }

        if (hasAudio)
        {
            EditorCurveBinding audioBinding = EditorCurveBinding.FloatCurve(
                "", typeof(AudioSource), "m_Enabled");
            AnimationCurve audioCurve = AnimationUtility.GetEditorCurve(clip, audioBinding);
            if (audioCurve == null || audioCurve.length < 2)
            {
                throw new InvalidOperationException(
                    $"AnimationClipの音声同期キーが{phaseName}に確認できません。"
                    + "AudioSource.m_Enabledのキーが2個以上必要です。");
            }
        }

        EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip);
        if (bindings == null || bindings.Length == 0)
            throw new InvalidOperationException($"AnimationClipにキーがありません（{phaseName}）。");
    }

    private static void SetSpatialAudioFloat(Component component, string memberName, float value)
    {
        if (component == null) throw new ArgumentNullException(nameof(component));
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        Type type = component.GetType();
        FieldInfo field = type.GetField(memberName, flags);
        if (field != null && field.FieldType == typeof(float))
        {
            field.SetValue(component, value);
            return;
        }

        PropertyInfo property = type.GetProperty(memberName, flags);
        if (property != null && property.PropertyType == typeof(float) && property.CanWrite)
        {
            property.SetValue(component, value, null);
            return;
        }

        throw new InvalidOperationException(
            $"VRCSpatialAudioSourceの{memberName}を設定できません。VRChat SDKの対応バージョンを確認してください。");
    }

    private static Type FindConcreteSpatialAudioSourceType()
    {
        // VRC_SpatialAudioSource in VRC.SDKBase is an abstract base class.
        // The component that Unity can actually attach is VRC.SDK3.Components.VRCSpatialAudioSource.
        Type exactType = FindLoadedType("VRC.SDK3.Components.VRCSpatialAudioSource");
        if (IsConcreteMonoBehaviour(exactType)) return exactType;

        // Support SDK package layouts that move the concrete class while ensuring
        // that the abstract VRC_SpatialAudioSource base class is never selected.
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { continue; }
            if (types == null) continue;

            foreach (Type type in types)
            {
                if (!IsConcreteMonoBehaviour(type) || type.Name != "VRCSpatialAudioSource") continue;
                for (Type baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
                {
                    if (baseType.Name == "VRC_SpatialAudioSource") return type;
                }
            }
        }

        return null;
    }

    private static bool IsConcreteMonoBehaviour(Type type)
    {
        return type != null
            && typeof(MonoBehaviour).IsAssignableFrom(type)
            && !type.IsAbstract
            && !type.ContainsGenericParameters;
    }

    private static Type FindLoadedType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type type = assembly.GetType(fullName, false);
            if (type != null) return type;
        }
        return null;
    }

    private static T CreateOrUpdateAsset<T>(T generatedAsset, string assetPath) where T : UnityEngine.Object
    {
        T existing = AssetDatabase.LoadAssetAtPath<T>(assetPath);
        if (existing == null)
        {
            if (File.Exists(assetPath)) AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(generatedAsset, assetPath);
            return generatedAsset;
        }

        // Copy serialized data onto the existing Unity object instead of replacing the asset.
        // This keeps its GUID stable and preserves all references from materials/meshes.
        EditorUtility.CopySerialized(generatedAsset, existing);
        EditorUtility.SetDirty(existing);
        UnityEngine.Object.DestroyImmediate(generatedAsset);
        return existing;
    }

    private string GetVideoAssetPrefix()
    {
        string sourceName = Path.GetFileNameWithoutExtension(sourceVideoPath ?? "");
        return MakeSafeAssetName(sourceName);
    }

    private string GetDataAssetPath(string fileName)
    {
        return GetDataAssetFolder() + "/" + GetVideoAssetPrefix() + "_" + fileName;
    }

    private string GetPlaybackPrefabAssetPath()
    {
        return outputAssetFolder + "/" + GetVideoAssetPrefix() + ".prefab";
    }

    private static string MakeSafeAssetName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Video";
        const string invalidChars = "<>:\"/\\|?*";
        StringBuilder result = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsControl(c) || invalidChars.IndexOf(c) >= 0) result.Append('_');
            else result.Append(c);
        }
        string safe = result.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(safe)) safe = "Video";
        string reserved = Path.GetFileNameWithoutExtension(safe);
        if (reserved.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || reserved.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(reserved, @"^(COM|LPT)[1-9]$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            safe = "_" + safe;
        return safe;
    }


    private void ValidateDataAssetFileNames(string dataFolder)
    {
        string prefix = GetVideoAssetPrefix() + "_";
        string absoluteFolder = Path.GetFullPath(dataFolder);
        if (!Directory.Exists(absoluteFolder))
            throw new DirectoryNotFoundException("Dataフォルダーが見つかりません：" + dataFolder);

        foreach (string fullPath in Directory.GetFiles(absoluteFolder, "*", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(fullPath);
            if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
            if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("動画名が付いていない生成ファイルがDataフォルダーに残っています：" + fileName);
        }
    }

    private string GetDataAssetFolder()
    {
        return outputAssetFolder + "/" + DataFolderName;
    }


    private static void EnsureAssetFolder(string folder)
    {
        string[] parts = folder.Split('/');
        string current = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string next = current + "/" + parts[i];
            if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(current, parts[i]);
            current = next;
        }
    }

    private static string MakeSafeName(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        return value.Replace(' ', '_');
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
