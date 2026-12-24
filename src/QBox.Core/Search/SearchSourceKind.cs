namespace QBox.Core.Search;

/// <summary>
/// 统一搜索显式来源类型；默认始终为 FilesAndApps，绝不改变普通搜索语义与排序。
/// </summary>
public enum SearchSourceKind
{
    FilesAndApps = 0,
    Clipboard = 1,
    Notes = 2,
    Commands = 3
}
