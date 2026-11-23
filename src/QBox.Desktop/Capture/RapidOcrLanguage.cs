namespace QBox.Desktop.Capture;

internal sealed record RapidOcrLanguage(string Label, string Detection, string Recognition, string Dictionary)
{
    internal const string Orientation = "ch_ppocr_mobile_v2.0_cls_infer.onnx";
    private const string DetectionV3 = "ch_PP-OCRv3_det_infer.onnx";

    internal static readonly RapidOcrLanguage SimplifiedChinese = new(
        "简体中文 v4", "ch_PP-OCRv4_det_infer.onnx", "rec_ch_PP-OCRv4_infer.onnx", "dict_chinese.txt");

    // 英文识别模型使用安装包里的独立英文词表，避免按简中文字表解码英文索引。
    internal static readonly RapidOcrLanguage English = new(
        "English", DetectionV3, "rec_en_PP-OCRv3_infer.onnx", "dict_en.txt");

    internal static IReadOnlyList<RapidOcrLanguage> All { get; } =
    [
        SimplifiedChinese,
        new("繁體中文", DetectionV3, "rec_chinese_cht_PP-OCRv3_infer.onnx", "dict_chinese_cht.txt"),
        English,
        new("日本語", DetectionV3, "rec_japan_PP-OCRv3_infer.onnx", "dict_japan.txt"),
        new("한국어", DetectionV3, "rec_korean_PP-OCRv3_infer.onnx", "dict_korean.txt"),
        new("Русский", DetectionV3, "rec_cyrillic_PP-OCRv3_infer.onnx", "dict_cyrillic.txt")
    ];

    internal bool IsInstalled(string directory) =>
        File.Exists(Path.Combine(directory, "models", Detection)) &&
        File.Exists(Path.Combine(directory, "models", Recognition)) &&
        File.Exists(Path.Combine(directory, "models", Dictionary));

    internal static bool AllInstalled(string directory) => All.All(language => language.IsInstalled(directory));
}
