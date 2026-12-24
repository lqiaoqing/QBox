namespace QBox.Core.Search;

public enum SearchCategory { All, Folder, Document, Image, Video, Audio, Archive, Code, Application, File }

// 每个查询独享一份统计。文件是汇总项，包含无扩展名和未单独列出的文件类型。
public sealed class SearchCategories(SearchCategory selected)
{
    private readonly int[] _counts = new int[Enum.GetValues<SearchCategory>().Length];
    public int this[SearchCategory category] => _counts[(int)category];

    private static readonly Dictionary<string, SearchCategory> Extensions = CreateExtensions();

    private static readonly HashSet<string> PreviewableTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".hxx", ".inl",
        ".rs", ".go", ".java", ".kt", ".kts", ".cs", ".fs", ".vb",
        ".py", ".pyw", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx",
        ".html", ".htm", ".css", ".scss", ".less", ".vue", ".svelte",
        ".php", ".rb", ".swift", ".lua", ".dart",
        ".s", ".asm", ".ld", ".lds", ".icf", ".sct",
        ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1", ".psm1",
        ".sql", ".json", ".jsonc", ".xml", ".xaml",
        ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".slnx", ".sln",
        ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".env", ".properties",
        ".gradle", ".cmake", ".mk", ".mak",
        ".txt", ".log", ".md", ".markdown", ".csv", ".tsv",
        ".gitignore", ".gitattributes", ".editorconfig", ".dockerignore"
    };

    private static readonly HashSet<string> PreviewableTextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Makefile", "GNUmakefile", "CMakeLists.txt", "Dockerfile",
        "Kconfig", "README", "LICENSE", "CHANGELOG"
    };

    /// <summary>
    /// 统一判断开发源码与配置文件是否支持纯文本预览；不影响搜索分类与排序统计。
    /// </summary>
    public static bool IsPreviewableTextFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var fileName = Path.GetFileName(path);
        if (PreviewableTextFileNames.Contains(fileName)) return true;
        var ext = Path.GetExtension(fileName);
        return ext.Length > 0 && PreviewableTextExtensions.Contains(ext);
    }

    private static Dictionary<string, SearchCategory> CreateExtensions()
    {
        var map = new Dictionary<string, SearchCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(SearchCategory category, string extensions)
        {
            foreach (var extension in extensions.Split(' ')) map.Add("." + extension, category);
        }
        Add(SearchCategory.Document, "doc docx docm xls xlsx xlsm ppt pptx pptm pdf txt md markdown csv rtf odt ods odp wps et dps epub pages numbers key");
        Add(SearchCategory.Image, "jpg jpeg png gif bmp webp svg ico tif tiff heic heif avif raw dng psd ai cr2 nef");
        Add(SearchCategory.Video, "mp4 mkv mov avi wmv flv m4v webm mpg mpeg m2ts rmvb 3gp vob");
        Add(SearchCategory.Audio, "mp3 wav flac aac ogg m4a wma opus ape aiff mid amr");
        Add(SearchCategory.Archive, "zip 7z rar tar gz bz2 xz tgz zst cab zipx");
        Add(SearchCategory.Code, "cs fs vb cpp c cc h hpp py pyw js jsx mjs ts tsx html htm css scss vue java kt go rs php rb swift lua sh bat cmd ps1 sql json xml yaml yml toml dart ipynb");
        Add(SearchCategory.Application, "exe");
        return map;
    }

    internal bool Include(SearchItemKind kind, ReadOnlySpan<char> name)
    {
        var category = kind switch
        {
            SearchItemKind.Directory => SearchCategory.Folder,
            SearchItemKind.Application => SearchCategory.Application,
            _ => Extensions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(Path.GetExtension(name), out var type)
                ? type : SearchCategory.File
        };
        _counts[(int)SearchCategory.All]++;
        _counts[(int)category]++;
        var file = category is not (SearchCategory.Folder or SearchCategory.Application);
        if (file && category != SearchCategory.File) _counts[(int)SearchCategory.File]++;
        return selected == SearchCategory.All || selected == category || (file && selected == SearchCategory.File);
    }
}
