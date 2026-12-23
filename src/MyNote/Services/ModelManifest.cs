namespace MyNote.Services;

public sealed record ModelFileSpec(
    string LocalFileName,
    string RemoteRelativePath,
    long ExpectedSize,
    string Sha256)
{
    public const long ResumeThresholdBytes = 10L * 1024 * 1024;

    public bool SupportsResume => ExpectedSize > ResumeThresholdBytes;
}

public sealed class ModelManifest
{
    public const string ModelScopeRevision = "313386ad7ffad360a4870fd1910f8ecaf1a05151";
    public const string HuggingFaceRevision = "75c43b069aac4d136ba6bc1122f995fedcfd2781";
    public const string ModelScopeBaseUrl =
        "https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/" + ModelScopeRevision + "/";
    public const string HfMirrorBaseUrl =
        "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/" + HuggingFaceRevision + "/";

    public static ModelManifest BgeSmallZhV15 { get; } = new(
    [
        new ModelFileSpec(
            "model.onnx",
            "onnx/model.onnx",
            94_851_877,
            "69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a"),
        new ModelFileSpec(
            "vocab.txt",
            "vocab.txt",
            109_540,
            "45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c"),
        new ModelFileSpec(
            "tokenizer_config.json",
            "tokenizer_config.json",
            367,
            "e6f3b96db926a37d4039995fbf5ad17de158dfb8f6343d607e4dbaad18d75f5a"),
        new ModelFileSpec(
            "special_tokens_map.json",
            "special_tokens_map.json",
            125,
            "b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3"),
        new ModelFileSpec(
            "config.json",
            "config.json",
            716,
            "d4193ead3a810fd694fa8a31d7fc72fbaebc0668b603e398734bf2f6538ff42f")
    ]);

    public ModelManifest(IReadOnlyList<ModelFileSpec> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        Files = files;
    }

    public IReadOnlyList<ModelFileSpec> Files { get; }

    public long TotalExpectedBytes => Files.Sum(f => f.ExpectedSize);

    public static IReadOnlyList<string> BuildSourceBaseUrls(string? customBaseUrl)
    {
        var list = new List<string>
        {
            ModelScopeBaseUrl.TrimEnd('/'),
            HfMirrorBaseUrl.TrimEnd('/')
        };

        string custom = customBaseUrl?.Trim() ?? string.Empty;
        if (custom.Length > 0)
        {
            list.Add(custom.TrimEnd('/'));
        }

        return list;
    }

    public static string BuildFileUrl(string sourceBaseUrl, string remoteRelativePath)
    {
        if (string.IsNullOrWhiteSpace(sourceBaseUrl))
        {
            throw new ArgumentException("下载源根地址不能为空。", nameof(sourceBaseUrl));
        }

        return sourceBaseUrl.TrimEnd('/') + "/" + remoteRelativePath.TrimStart('/');
    }
}
