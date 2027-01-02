using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using MyNote.Infrastructure;

namespace MyNote.Services;

public sealed class BgeEmbeddingService : IDisposable
{
    public const string HiddenStateOutputName = "last_hidden_state";

    private readonly InferenceSession _session;
    private readonly BgeTextEncoder _encoder;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly bool _hasTokenTypeIds;
    private readonly int _hiddenSize;
    private readonly IAppLogger? _logger;
    private bool _disposed;

    static BgeEmbeddingService()
    {
        OnnxRuntimeNativeLoader.EnsureLoaded();
    }

    public BgeEmbeddingService(string modelDirectory, IAppLogger? logger = null, BgeTextEncoder? encoder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        _logger = logger;
        string modelPath = Path.Combine(modelDirectory, "model.onnx");
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException($"未找到 ONNX 模型文件：{modelPath}");
        }

        _encoder = encoder ?? new BgeTextEncoder(modelDirectory);
        OnnxRuntimeNativeLoader.EnsureLoaded();
        _session = CreateSession(modelPath);

        foreach ((string name, NodeMetadata meta) in _session.InputMetadata)
        {
            _logger?.Log(AppLogLevel.Info, $"ONNX 输入 {name}：{meta.ElementDataType} [{string.Join(",", meta.Dimensions)}]");
        }

        ValidateInputMetadata("input_ids");
        ValidateInputMetadata("attention_mask");
        if (_session.InputMetadata.ContainsKey("token_type_ids"))
        {
            ValidateInputMetadata("token_type_ids");
            _hasTokenTypeIds = true;
        }
        else
        {
            _hasTokenTypeIds = false;
            _logger?.Log(AppLogLevel.Warn, "ONNX 模型 InputMetadata 不含 token_type_ids，推理时仅传 input_ids 与 attention_mask。");
        }

        if (!_session.OutputMetadata.TryGetValue(HiddenStateOutputName, out NodeMetadata? outputMeta)
            || outputMeta.ElementDataType != TensorElementType.Float
            || outputMeta.Dimensions.Length != 3)
        {
            throw new InvalidDataException($"ONNX 模型缺少 {HiddenStateOutputName} 三维 float 输出。");
        }

        _hiddenSize = outputMeta.Dimensions[2] > 0 ? outputMeta.Dimensions[2] : 512;
        if (_hiddenSize != 512)
        {
            throw new InvalidDataException($"ONNX last_hidden_state 维度为 {_hiddenSize}，与 bge-small-zh-v1.5 的 512 维不符。");
        }
    }

    public int HiddenSize => _hiddenSize;
    public bool HasTokenTypeIds => _hasTokenTypeIds;

    public float[] EncodeDocument(string text) => EncodeInput(_encoder.EncodeDocument(text));
    public float[] EncodeQuery(string text) => EncodeInput(_encoder.EncodeQuery(text));

    public Task<float[]> EncodeDocumentAsync(string text, CancellationToken cancellationToken = default)
        => Task.Run(() => EncodeDocument(text), cancellationToken);

    public Task<float[]> EncodeQueryAsync(string text, CancellationToken cancellationToken = default)
        => Task.Run(() => EncodeQuery(text), cancellationToken);

    public float[] EncodeInput(BgeModelInput input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length == 0 || input.AttentionMask.Length != input.Length || input.TokenTypeIds.Length != input.Length)
        {
            throw new ArgumentException("ONNX 输入三个张量的序列长度不一致或为空。", nameof(input));
        }

        _inferenceGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var inputIds = new DenseTensor<long>(new[] { 1, input.Length });
            var attentionMask = new DenseTensor<long>(new[] { 1, input.Length });
            for (int i = 0; i < input.Length; i++)
            {
                inputIds[0, i] = input.InputIds[i];
                attentionMask[0, i] = input.AttentionMask[i];
            }

            var feeds = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask)
            };

            DenseTensor<long>? typeTensor = null;
            if (_hasTokenTypeIds)
            {
                typeTensor = new DenseTensor<long>(new[] { 1, input.Length });
                for (int i = 0; i < input.Length; i++)
                {
                    typeTensor[0, i] = input.TokenTypeIds[i];
                }

                feeds.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", typeTensor));
            }

            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session.Run(feeds);
            Tensor<float>? hidden = null;
            foreach (var item in results)
            {
                if (string.Equals(item.Name, HiddenStateOutputName, StringComparison.Ordinal))
                {
                    hidden = item.AsTensor<float>();
                    break;
                }
            }

            if (hidden == null)
            {
                throw new InvalidDataException($"ONNX 输出中未找到 {HiddenStateOutputName}。");
            }

            var vector = new float[_hiddenSize];
            for (int i = 0; i < _hiddenSize; i++)
            {
                vector[i] = hidden[0, 0, i];
            }

            double sumSquares = 0;
            foreach (float v in vector)
            {
                sumSquares += (double)v * v;
            }

            double norm = Math.Sqrt(sumSquares);
            if (norm <= 0 || double.IsNaN(norm) || double.IsInfinity(norm))
            {
                throw new InvalidOperationException($"BGE 输出 [CLS] 向量 L2 范数异常（{norm}），无法归一化。");
            }

            for (int i = 0; i < _hiddenSize; i++)
            {
                vector[i] = (float)(vector[i] / norm);
            }

            return vector;
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    private void ValidateInputMetadata(string name)
    {
        if (!_session.InputMetadata.TryGetValue(name, out NodeMetadata? meta)
            || meta.ElementDataType != TensorElementType.Int64
            || !meta.IsTensor
            || meta.Dimensions.Length != 2)
        {
            throw new InvalidDataException($"ONNX 输入 {name} 缺失或不是二维 Int64 张量。");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static InferenceSession CreateSession(string modelPath)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount)),
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING
        };
        return new InferenceSession(modelPath, options);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inferenceGate.Wait();
        try
        {
            _session.Dispose();
        }
        finally
        {
            _inferenceGate.Release();
            _inferenceGate.Dispose();
        }
    }
}

internal static class OnnxRuntimeNativeLoader
{
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadWithAlteredSearchPath = 0x00000008;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string NewDirectory);

    private static readonly object Gate = new();
    private static readonly List<IntPtr> LoadedHandles = new();
    private static bool _loaded;

    public static string? LoadedOnnxRuntimePath { get; private set; }

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded)
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                string[] baseDirs =
                [
                    AppContext.BaseDirectory,
                    Path.GetDirectoryName(typeof(OnnxRuntimeNativeLoader).Assembly.Location) ?? AppContext.BaseDirectory
                ];

                string? nativeDll = baseDirs
                    .SelectMany(dir => new[]
                    {
                        Path.Combine(dir, "onnxruntime.dll"),
                        Path.Combine(dir, "runtimes", "win-x64", "native", "onnxruntime.dll")
                    })
                    .FirstOrDefault(File.Exists);

                if (nativeDll == null)
                {
                    throw new DllNotFoundException("未在应用程序目录找到随包分发的 onnxruntime.dll，拒绝加载系统旧版 ONNX Runtime。");
                }

                string nativeDir = Path.GetDirectoryName(nativeDll)!;
                AddDllDirectory(nativeDir);

                string[] vcNames =
                [
                    "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll",
                    "concrt140.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
                    "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "vcomp140.dll"
                ];

                foreach (string name in vcNames)
                {
                    string candidate = Path.Combine(nativeDir, name);
                    if (File.Exists(candidate))
                    {
                        IntPtr h = LoadLibraryEx(candidate, IntPtr.Zero, LoadWithAlteredSearchPath);
                        if (h != IntPtr.Zero)
                        {
                            LoadedHandles.Add(h);
                        }
                    }
                }

                if (!File.Exists(Path.Combine(nativeDir, "msvcp140.dll"))
                    && NativeLibrary.TryLoad("msvcp140.dll", out IntPtr systemMsvc))
                {
                    LoadedHandles.Add(systemMsvc);
                }

                // 必须先加载 onnxruntime.dll 主库（指定 LOAD_WITH_ALTERED_SEARCH_PATH 使其在同目录解析依赖），
                // 再加载依赖它的 onnxruntime_providers_shared.dll，避免按完整路径预加载时找不到同目录依赖。
                IntPtr ortHandle = LoadLibraryEx(nativeDll, IntPtr.Zero, LoadWithAlteredSearchPath);
                if (ortHandle == IntPtr.Zero)
                {
                    int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    throw new DllNotFoundException(
                        $"加载本地 ONNX Runtime 原生库失败（路径 {nativeDll}，Win32Error={err}）。程序目录应同时包含 onnxruntime.dll 与 VC 运行库 DLL（msvcp140.dll、vcruntime140.dll 等）。");
                }

                LoadedHandles.Add(ortHandle);
                LoadedOnnxRuntimePath = Path.GetFullPath(nativeDll);

                string providersShared = Path.Combine(nativeDir, "onnxruntime_providers_shared.dll");
                if (File.Exists(providersShared))
                {
                    IntPtr provHandle = LoadLibraryEx(providersShared, IntPtr.Zero, LoadWithAlteredSearchPath);
                    if (provHandle == IntPtr.Zero)
                    {
                        int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        throw new DllNotFoundException($"加载 ONNX 依赖库失败（Win32Error={err}）：{providersShared}");
                    }

                    LoadedHandles.Add(provHandle);
                }
            }
            else
            {
                string[] baseDirs =
                [
                    AppContext.BaseDirectory,
                    Path.GetDirectoryName(typeof(OnnxRuntimeNativeLoader).Assembly.Location) ?? AppContext.BaseDirectory
                ];

                string? dylibPath = baseDirs
                    .SelectMany(dir => new[]
                    {
                        Path.Combine(dir, "libonnxruntime.dylib"),
                        Path.Combine(dir, "runtimes", "osx-arm64", "native", "libonnxruntime.dylib")
                    })
                    .FirstOrDefault(File.Exists);

                if (dylibPath == null)
                {
                    throw new DllNotFoundException("未找到随包分发的 libonnxruntime.dylib。请确认应用目录或 runtimes/osx-arm64/native 中包含该原生库。");
                }

                try
                {
                    IntPtr handle = NativeLibrary.Load(dylibPath);
                    LoadedHandles.Add(handle);
                    LoadedOnnxRuntimePath = Path.GetFullPath(dylibPath);
                }
                catch (Exception ex)
                {
                    throw new DllNotFoundException($"加载随包 libonnxruntime.dylib 失败（路径：{dylibPath}）：{ex.Message}", ex);
                }
            }

            _loaded = true;
        }
    }
}
