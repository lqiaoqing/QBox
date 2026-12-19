namespace QBox.Core.Notes.Sync;

/// <summary>
/// 单个实体的修订图合并视图。
/// </summary>
public sealed record EntityMergeState(
    string VaultId,
    SyncEntityType EntityType,
    string EntityId,
    SyncRevision[] AllRevisions,
    SyncRevision[] TipRevisions,
    SyncRevision? SelectedRevision,
    SyncConflictGroup? Conflict,
    string[] QuarantinedReasons);

/// <summary>
/// 纯函数多机合并与冲突规划引擎：严禁使用设备时钟或提交序号判定内容胜负。
/// </summary>
public sealed class SyncMergeEngine
{
    private readonly Dictionary<string, SyncRevision> _revisionsById = new(StringComparer.Ordinal);
    private readonly Dictionary<(SyncEntityType Type, string Id), HashSet<string>> _entityRevisionIds = new();
    private readonly List<string> _quarantined = [];
    private readonly string _vaultId;

    public SyncMergeEngine(string vaultId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultId);
        _vaultId = vaultId;
    }

    public string VaultId => _vaultId;
    public IReadOnlyCollection<SyncRevision> AllRevisions => _revisionsById.Values;
    public IReadOnlyList<string> QuarantinedReasons => _quarantined;

    /// <summary>
    /// 幂等导入一条修订：校验协议、库 ID、内容哈希、同 ID 篡改、跨实体父引用与自环。
    /// </summary>
    public bool TryAddRevision(SyncRevision revision, out string? error)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.Schema != SyncProtocolConstants.SchemaVersion)
        {
            error = $"未知修订协议版本：{revision.Schema}";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }
        if (!string.Equals(revision.VaultId, _vaultId, StringComparison.Ordinal))
        {
            error = "修订所属库 ID 不匹配";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }
        if (!SyncCanonical.IsValidId(revision.EntityId) || !SyncCanonical.IsValidId(revision.RevisionId))
        {
            error = "实体 ID 或修订 ID 格式非法";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }

        var expectedHash = SyncCanonical.ComputePayloadHash(revision.Kind, revision.EntityType, revision.Card, revision.PinTag);
        if (!string.Equals(expectedHash, revision.PayloadHash, StringComparison.OrdinalIgnoreCase))
        {
            error = "修订内容哈希校验失败";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }

        if (revision.ParentIds.Any(pid => string.Equals(pid, revision.RevisionId, StringComparison.Ordinal)))
        {
            error = "修订包含自引用祖先";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }

        if (_revisionsById.TryGetValue(revision.RevisionId, out var existing))
        {
            if (string.Equals(existing.PayloadHash, revision.PayloadHash, StringComparison.OrdinalIgnoreCase) &&
                existing.EntityType == revision.EntityType &&
                string.Equals(existing.EntityId, revision.EntityId, StringComparison.Ordinal) &&
                existing.ParentIds.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(revision.ParentIds.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            {
                error = null;
                return false; // 幂等重复投递，无操作。
            }
            error = "检测到同修订 ID 但内容不同的冲突/篡改记录";
            _quarantined.Add($"{revision.RevisionId}: {error}");
            return false;
        }

        // 校验已存在的父修订必须属于同一实体。
        foreach (var parentId in revision.ParentIds)
        {
            if (_revisionsById.TryGetValue(parentId, out var parent) &&
                (parent.EntityType != revision.EntityType || !string.Equals(parent.EntityId, revision.EntityId, StringComparison.Ordinal)))
            {
                error = $"父修订 {parentId} 属于其他实体";
                _quarantined.Add($"{revision.RevisionId}: {error}");
                return false;
            }
        }

        _revisionsById[revision.RevisionId] = revision;
        var key = (revision.EntityType, revision.EntityId);
        if (!_entityRevisionIds.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _entityRevisionIds[key] = set;
        }
        set.Add(revision.RevisionId);
        error = null;
        return true;
    }

    public IEnumerable<(SyncEntityType Type, string Id)> EnumerateEntities() => _entityRevisionIds.Keys;

    public string[] GetTipRevisionIds(SyncEntityType entityType, string entityId) =>
        ComputeEntityState(entityType, entityId, null).TipRevisions.Select(r => r.RevisionId).ToArray();

    /// <summary>
    /// 计算指定实体的末端集合、可见版本与冲突组。
    /// </summary>
    public EntityMergeState ComputeEntityState(
        SyncEntityType entityType,
        string entityId,
        Func<string, string>? deviceAliasResolver = null)
    {
        var key = (entityType, entityId);
        if (!_entityRevisionIds.TryGetValue(key, out var idSet) || idSet.Count == 0)
            return new EntityMergeState(_vaultId, entityType, entityId, [], [], null, null, []);

        var all = idSet.Select(id => _revisionsById[id])
            .OrderBy(r => r.RevisionId, StringComparer.Ordinal)
            .ToArray();

        var localQuarantine = new List<string>();
        // 检查缺失父修订与循环。
        foreach (var rev in all)
        {
            foreach (var pid in rev.ParentIds)
            {
                if (!idSet.Contains(pid))
                    localQuarantine.Add($"修订 {rev.RevisionId} 缺少祖先 {pid}");
            }
        }

        if (HasCycle(all, idSet))
        {
            localQuarantine.Add("修订图存在循环引用，已隔离");
            return new EntityMergeState(_vaultId, entityType, entityId, all, all, null, null, [.. localQuarantine]);
        }

        // 计算未被任何后继引用的末端修订集合（Tips）。
        var referencedAsParent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rev in all)
        {
            foreach (var pid in rev.ParentIds)
                referencedAsParent.Add(pid);
        }

        var tips = all
            .Where(r => !referencedAsParent.Contains(r.RevisionId))
            .OrderBy(r => r.RevisionId, StringComparer.Ordinal)
            .ToArray();

        if (tips.Length == 1)
        {
            return new EntityMergeState(_vaultId, entityType, entityId, all, tips, tips[0], null, [.. localQuarantine]);
        }

        // 多个并发末端：若完整业务内容完全相同，只展示一份，但保留所有末端供下一次编辑继承。
        var distinctBusinessHashes = tips.Select(GetBusinessFingerprint).Distinct(StringComparer.Ordinal).ToArray();
        if (distinctBusinessHashes.Length == 1)
        {
            return new EntityMergeState(_vaultId, entityType, entityId, all, tips, tips[0], null, [.. localQuarantine]);
        }

        // 有真实差异：保守地形成稳定冲突组。删除/移除与修改并发时，优先保持修改版可见并保留删除意图提示。
        var hasDeleteIntent = tips.Any(IsDeleteIntent);
        var visibleCandidate = tips.FirstOrDefault(r => !IsDeleteIntent(r)) ?? tips[0];
        var tipIds = tips.Select(t => t.RevisionId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var conflictId = SyncCanonical.ComputeConflictId(_vaultId, entityId, tipIds);
        var branches = tips.Select(t => new SyncConflictBranch(
            t,
            deviceAliasResolver?.Invoke(t.DeviceId) ?? $"电脑-{t.DeviceId[..Math.Min(4, t.DeviceId.Length)]}",
            t.Card?.Content ?? (t.PinTag != null ? $"置顶标签：{t.PinTag.Tag} = {(t.PinTag.IsPinned ? "置顶" : "取消置顶")}" : "(移除标记)"),
            t.Card?.Attachments.Length ?? 0,
            IsDeleteIntent(t))).ToArray();

        var conflict = new SyncConflictGroup(conflictId, _vaultId, entityType, entityId, tipIds, branches, hasDeleteIntent);
        return new EntityMergeState(_vaultId, entityType, entityId, all, tips, visibleCandidate, conflict, [.. localQuarantine]);
    }

    public SyncConflictGroup[] GetAllConflicts(Func<string, string>? deviceAliasResolver = null) =>
        _entityRevisionIds.Keys
            .Select(k => ComputeEntityState(k.Type, k.Id, deviceAliasResolver).Conflict)
            .Where(c => c != null)
            .Cast<SyncConflictGroup>()
            .OrderBy(c => c.EntityType)
            .ThenBy(c => c.EntityId, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// 规划冲突解决修订：支持“保留两份”（稳定派生新 ID，跨端重复执行不会无限生成副本）与“采用此版本”。
    /// </summary>
    public SyncRevision[] BuildConflictResolutionRevisions(
        SyncConflictGroup conflict,
        ConflictResolutionChoice choice,
        string selectedRevisionId,
        string deviceId,
        string operationId,
        DateTimeOffset now)
    {
        var currentState = ComputeEntityState(conflict.EntityType, conflict.EntityId);
        var currentTipIds = currentState.TipRevisions.Select(r => r.RevisionId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (!currentTipIds.SequenceEqual(conflict.TipRevisionIds.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidOperationException("冲突末端已发生变化，请刷新后再处理");

        var chosen = currentState.TipRevisions.FirstOrDefault(r => string.Equals(r.RevisionId, selectedRevisionId, StringComparison.Ordinal))
            ?? throw new ArgumentException("选择的分支不存在于当前冲突末端", nameof(selectedRevisionId));

        var resolvedKind = IsDeleteIntent(chosen) ? SyncRevisionKind.Remove : SyncRevisionKind.Resolve;
        var primaryHash = SyncCanonical.ComputePayloadHash(resolvedKind, conflict.EntityType, chosen.Card, chosen.PinTag);
        var primaryRev = new SyncRevision(
            SyncProtocolConstants.SchemaVersion,
            _vaultId,
            conflict.EntityType,
            conflict.EntityId,
            $"res-{conflict.ConflictId[..12]}-{chosen.RevisionId[..Math.Min(8, chosen.RevisionId.Length)]}",
            currentTipIds,
            operationId,
            deviceId,
            now,
            resolvedKind,
            chosen.Card,
            chosen.PinTag,
            primaryHash);

        if (choice == ConflictResolutionChoice.UseVersion || conflict.EntityType == SyncEntityType.PinTag)
            return [primaryRev];

        // 保留两份：原实体 ID 保留所选版本，其余活跃分支按 (conflictId, branchRevisionId) 派生稳定新卡片 ID。
        var results = new List<SyncRevision> { primaryRev };
        foreach (var branch in currentState.TipRevisions)
        {
            if (string.Equals(branch.RevisionId, chosen.RevisionId, StringComparison.Ordinal)) continue;
            if (IsDeleteIntent(branch) || branch.Card == null) continue;
            var derivedCardId = SyncCanonical.DeriveKeepBothCardId(conflict.ConflictId, branch.RevisionId);
            var copyPayload = branch.Card with
            {
                IsDeleted = false,
                DeletedAt = null,
                UpdatedAt = branch.Card.UpdatedAt
            };
            var copyHash = SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, copyPayload, null);
            var copyRevId = $"kb-{SyncCanonical.ComputeSha256Hex($"{conflict.ConflictId}|{branch.RevisionId}")[..16]}";
            results.Add(new SyncRevision(
                SyncProtocolConstants.SchemaVersion,
                _vaultId,
                SyncEntityType.Card,
                derivedCardId,
                copyRevId,
                [],
                operationId,
                deviceId,
                now,
                SyncRevisionKind.Put,
                copyPayload,
                null,
                copyHash));
        }
        return [.. results];
    }

    public static bool IsDeleteIntent(SyncRevision revision) =>
        revision.Kind is SyncRevisionKind.Remove or SyncRevisionKind.Trash ||
        (revision.Card?.IsDeleted == true);

    private static string GetBusinessFingerprint(SyncRevision revision)
    {
        if (revision.EntityType == SyncEntityType.PinTag && revision.PinTag != null)
            return $"pin:{revision.PinTag.Tag}:{revision.PinTag.IsPinned}";
        if (revision.Kind == SyncRevisionKind.Remove)
            return "remove";
        return revision.Card == null ? "null" : SyncCanonical.ComputeCardBusinessHash(revision.Card);
    }

    private static bool HasCycle(SyncRevision[] all, HashSet<string> localIds)
    {
        var byId = all.ToDictionary(r => r.RevisionId, StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=未访, 1=访问中, 2=完成

        bool Dfs(string id)
        {
            if (state.TryGetValue(id, out var s))
                return s == 1;
            state[id] = 1;
            if (byId.TryGetValue(id, out var node))
            {
                foreach (var pid in node.ParentIds)
                {
                    if (localIds.Contains(pid) && Dfs(pid))
                        return true;
                }
            }
            state[id] = 2;
            return false;
        }

        return all.Any(r => Dfs(r.RevisionId));
    }

    /// <summary>
    /// 评估一批操作是否触发大量删除保护。
    /// </summary>
    public static MassDeleteAssessment EvaluateMassDelete(int removedCount, int totalLibraryCount, bool containsEmptyTrash)
    {
        if (containsEmptyTrash)
            return new(true, removedCount, totalLibraryCount, true, "清空回收站操作需要二次确认并保留可恢复备份");

        if (removedCount >= SyncProtocolConstants.MassDeleteAbsoluteThreshold)
            return new(true, removedCount, totalLibraryCount, false, $"累计移除 {removedCount} 条卡片，达到批量删除保护阈值（{SyncProtocolConstants.MassDeleteAbsoluteThreshold} 条）");

        if (totalLibraryCount > SyncProtocolConstants.MassDeleteMinLibrarySize &&
            removedCount > 0 &&
            (double)removedCount / totalLibraryCount >= SyncProtocolConstants.MassDeleteRatioThreshold)
        {
            return new(true, removedCount, totalLibraryCount, false, $"累计移除 {removedCount}/{totalLibraryCount} 条卡片（达到 20% 保护阈值）");
        }

        return new(false, removedCount, totalLibraryCount, false, "");
    }
}
