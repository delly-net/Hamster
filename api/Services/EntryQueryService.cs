using System.Globalization;
using Hamster.Api.Data.Entities;
using SqlSugar;

namespace Hamster.Api.Services;

/// <summary>
/// 基于 SqlSugar 的账目明细查询实现。
/// </summary>
/// <param name="db">SqlSugar 客户端（单例 Scope，可安全并发使用）。</param>
/// <param name="accounts">
/// 账户服务：本服务只借用它的**可见性判定**（列出当前用户可见的账户），不写任何账户数据。
/// 依赖方向不成环——<see cref="AccountService"/> 只依赖 <see cref="ITransactionService"/>，
/// 不会回头依赖本服务。
/// </param>
public sealed class EntryQueryService(ISqlSugarClient db, IAccountService accounts) : IEntryQueryService
{
    /// <summary>
    /// 标签关联按交易主键分块查询时每块的主键数。
    /// </summary>
    /// <remarks>
    /// 一次 <c>IN</c> 带上万个主键会撞上 Sqlite 的 SQL 变量上限（默认 999 或 32766，取决于构建），
    /// 而日报表的区间可达一年、交易笔数可能上万。400 既远低于任何构建的下限，
    /// 又不至于把往返次数堆得太多。
    /// </remarks>
    private const int TAG_LINK_CHUNK_SIZE = 400;

    /// <inheritdoc />
    public async Task<EntryQueryPage> QueryAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        DateTime? from,
        DateTime? to,
        IReadOnlyCollection<int>? accountIds,
        IReadOnlyCollection<int>? tagIds,
        IReadOnlyCollection<TransactionType>? types,
        int page,
        int pageSize,
        bool descending = false,
        CancellationToken cancellationToken = default)
    {
        // 可见账户集一次取回、**两用**（账户名来源 + 明细行过滤依据），两者的口径不同故拆成两个集合。
        // 取数与拆分都收在 ResolveVisibleAccountsAsync 里：本方法与 ListSummariesAsync 用的是同一份
        // 「哪些账户算数」的判据，各写一份迟早漂移成「明细里看不见、摘要候选里却选得到」。
        var (nameById, moneyIds) = await ResolveVisibleAccountsAsync(
            accountSetId,
            userId,
            isAdmin,
            cancellationToken);

        // 目标账户集：未指定账户时即全部**钱账户**；指定了则与钱账户集**求交**而非报错
        // （不可见的账户、以及往来账户都被静默剔除，交集为空就返回空页——
        // 不泄露「该账户是否存在」）。求交同时挡住「传往来账户主键」这条路径：
        // 候选列表（前端）本就不含往来账户，这里再挡一次，直接构造的请求也查不到它们。
        var targetIds = accountIds is null || accountIds.Count == 0
            ? moneyIds.ToArray()
            : accountIds.Where(moneyIds.Contains).Distinct().ToArray();

        if (targetIds.Length == 0)
        {
            return EmptyPage(page, pageSize);
        }

        // 标签筛选集：去重后即条件用的一份（**不与任何集合求交**，与 targetIds 的处理刻意不同）。
        // 不属于本账套的标签主键在这里不需要被剔除：它匹配不到任何关联行，
        // 结果与「该标签在库里不存在」完全相同，而这正是想要的——报错才会变成探针（见接口注释）。
        var tagFilter = tagIds is null || tagIds.Count == 0
            ? []
            : tagIds.Distinct().ToArray();

        // 类型筛选集：与 tagIds 同样是「去重后即条件用的一份」，不做任何求交——类型是交易头上的枚举，
        // 没有可见性维度（不存在「别人的交易类型」），未知取值在端点层就被拦成 400，不会走到这里。
        var typeFilter = types is null || types.Count == 0
            ? []
            : types.Distinct().ToArray();

        // 条件先落到非空局部变量再进表达式树：SqlSugar 对「DateTime 与 DateTime? 比较」的翻译不可靠，
        // 拆开后表达式里只剩两个 DateTime 的比较。
        var hasFrom = from is not null;
        var fromValue = from ?? default;
        var hasTo = to is not null;
        var toValue = to ?? default;

        // 计数与取数各自新建查询对象：ISugarQueryable 是会被链式方法改写的，
        // 复用同一个实例会让计数结果带上分页条件。
        var total = await BuildBaseQuery(
                accountSetId, targetIds, hasFrom, fromValue, hasTo, toValue, tagFilter, typeFilter)
            .CountAsync(cancellationToken);

        if (total == 0)
        {
            return EmptyPage(page, pageSize);
        }

        // 先投影再排序分页：投影后的查询只带一个泛型参数，`OrderBy` / `Skip` / `Take` 的签名明确，
        // 不会在「联表双泛型」的链式方法里撞上重载歧义。
        // **`MergeTable()` 不可省**：`Select` 之后 SqlSugar 仍把查询视为双表联查，
        // 直接接单参数 `OrderBy(row => ...)` 会撞上别名一致性检查（要求排序 lambda 的形参名与联表别名一致）
        // 并抛「多表查询存在别名不一致」。MergeTable 把投影结果集并成单表，此后排序分页不再受此限制
        // ——这是该异常提示给出的官方出路。投影里的每个属性都直接来自某个表的列，故排序键仍是确切的表列。
        // 三级排序键的最后一级是明细主键，它让「同一时刻的多条明细」也有确定次序——
        // 否则翻页时同一行可能在两页里各出现一次。
        // 倒序时**三级键逐级反向**（同一个方向变量套在三处），得到的是升序结果的严格逆序：
        // 只反第一级的话，同一时刻的多条明细在两种方向下的先后会不一致，翻页同样可能重复或漏行。
        var orderType = descending ? OrderByType.Desc : OrderByType.Asc;
        var rows = await BuildBaseQuery(
                accountSetId, targetIds, hasFrom, fromValue, hasTo, toValue, tagFilter, typeFilter)
            .Select((entry, tx) => new EntryRow
            {
                EntryId = entry.Id,
                TransactionId = entry.TransactionId,
                AccountId = entry.AccountId,
                Direction = entry.Direction,
                Amount = entry.Amount,
                OccurredAt = tx.OccurredAt,
                Summary = tx.Summary,
                Remark = tx.Remark,
                Type = tx.Type,
                // 只取分类主键，名称稍后批量解析：分类名要查分类表，而联表已到两张表，
                // 再挂一张会让 BuildBaseQuery 变成三表联查（它的别名一致性本就脆弱）。
                // 名称也不随交易行冗余存储——那样分类改名后历史明细会停留在旧名字上。
                CategoryId = tx.CategoryId,
            })
            .MergeTable()
            .OrderBy(row => row.OccurredAt, orderType)
            .OrderBy(row => row.TransactionId, orderType)
            .OrderBy(row => row.EntryId, orderType)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var counterparties = await ResolveCounterpartiesAsync(rows, nameById, cancellationToken);
        var categoryNames = await ResolveCategoryNamesAsync(rows, cancellationToken);
        var tagsByTransaction = await ResolveTagsAsync(rows, cancellationToken);

        var items = rows
            .Select(row =>
            {
                var counterparty = counterparties[row.EntryId];

                // 分类主键与名称**从同一处取**，故同生同灭：只给出主键而名字查不到，
                // 界面上就是一个渲染不出任何文字的空档（分类行只软删除，正常不会查不到）。
                int? categoryId = null;
                string? categoryName = null;
                if (row.CategoryId is { } id && categoryNames.TryGetValue(id, out var resolved))
                {
                    categoryId = id;
                    categoryName = resolved;
                }

                // 「这条明细是否挂在主账户上」的判据只有一处定义（含收入为何是借方、
                // 支出与转账为何同向），见 TransactionTypeExtensions.PrimaryDirection。
                // **在内存里算、不进 Select 投影**：SqlSugar 不翻译扩展方法（同上面 moneyIds 那处）。
                // 期初余额没有主账户方向（PrimaryDirection 返回 null），故期初行恒为 false——
                // 那不是「算不出来」，而是该概念对它本就不存在（详见 EntryQueryRow.IsPrimary 的说明）。
                var isPrimary = row.Type.PrimaryDirection() is { } primaryDirection
                    && row.Direction == primaryDirection;

                return new EntryQueryRow(
                    row.EntryId,
                    row.TransactionId,
                    row.OccurredAt,
                    row.Summary,
                    row.Remark,
                    row.Type,
                    row.AccountId,
                    nameById[row.AccountId],
                    row.Direction,
                    row.Amount,
                    counterparty.Kind,
                    counterparty.AccountId,
                    counterparty.Name,
                    categoryId,
                    categoryName,
                    isPrimary,
                    // 标签按**交易**取（同一笔交易的两条明细得到同一份），查不到即空列表。
                    // 与分类一样「没有标签」是合法常态，故不做任何占位
                    tagsByTransaction.TryGetValue(row.TransactionId, out var tags) ? tags : []);
            })
            .ToArray();

        return new EntryQueryPage(items, total, page, pageSize);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntrySummaryOption>> ListSummariesAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        IReadOnlyCollection<TransactionType>? types,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // 可见账户集里的**钱账户**才是「一条摘要在账目明细里看不看得见」的判据，
        // 与 QueryAsync 共用同一处取数（见 ResolveVisibleAccountsAsync）。
        var (_, moneyIds) = await ResolveVisibleAccountsAsync(
            accountSetId,
            userId,
            isAdmin,
            cancellationToken);

        // 没有钱账户就没有任何明细行，也就没有任何可复用的摘要；limit <= 0 时调用方要的是空列表
        // （端点层已把非法 limit 拦成 400，这一支是防御）。两种情形都不必查库。
        if (moneyIds.Length == 0 || limit <= 0)
        {
            return [];
        }

        var typeFilter = types is null || types.Count == 0
            ? []
            : types.Distinct().ToArray();

        // **查交易头、不联明细**：分组要的是「一笔算一次」，而联表明细会让一笔交易出现两行
        // （借贷各一行），把计数与分组都乘开。明细只用来判「这笔交易在本账套的钱账户上有没有行」，
        // 那是 EXISTS 的语义，用相关子查询表达（与 BuildBaseQuery 里的标签条件是同一条通道）。
        // 单表查询也顺带避开联表投影的别名一致性检查——那条坑见 QueryAsync 里 MergeTable() 的注释。
        var rows = await db.Queryable<Transaction>()
            .Where(tx => tx.AccountSetId == accountSetId)
            .WhereIF(typeFilter.Length > 0, tx => typeFilter.Contains(tx.Type))
            .Where(tx => SqlFunc.Subqueryable<TransactionEntry>()
                .Where(entry => entry.TransactionId == tx.Id && moneyIds.Contains(entry.AccountId))
                .Any())
            .GroupBy(tx => tx.Summary)
            .Select(tx => new SummaryAggregateRow
            {
                Summary = tx.Summary,
                LastUsedAt = SqlFunc.AggregateMax(tx.OccurredAt),
                UsageCount = SqlFunc.AggregateCount(tx.Id),
            })
            // 三级排序键：最近使用的在前；同一时刻用得更勤的在前；再按摘要升序兜底
            // ——最后一档不是装饰：它让「同一时刻、同样次数」的两条摘要有确定次序，
            // 否则同一份数据两次请求的行序可以不同，界面上候选的先后会莫名跳动。
            .OrderBy(row => row.LastUsedAt, OrderByType.Desc)
            .OrderBy(row => row.UsageCount, OrderByType.Desc)
            .OrderBy(row => row.Summary, OrderByType.Asc)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return
        [
            .. rows.Select(row => new EntrySummaryOption(
                row.Summary,
                // 时间**原样透传**（从 Sqlite 读回时 DateTimeKind 为 Unspecified）：把 Kind 补成 UTC
                // 是**出参呈现**层的事，与 EntryDto.From 同一处取舍——服务层只如实给出库里的值，
                // 两处各补一次会让「谁负责补 Kind」这个问题有两个答案
                row.LastUsedAt,
                row.UsageCount)),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CounterpartyUsageCount>> ListCounterpartyUsageAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        int? categoryId,
        IReadOnlyCollection<TransactionType>? types,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        // 与 QueryAsync / ListSummariesAsync 共用同一份可见账户判据：只有「用户看得见的账户」
        // 才可能成为候选，才值得统计。含往来账户（收支的对手方正是它），不含账本账户。
        var (visibleNames, _) = await ResolveVisibleAccountsAsync(
            accountSetId,
            userId,
            isAdmin,
            cancellationToken);

        if (visibleNames.Count == 0)
        {
            return [];
        }

        var typeFilter = types is null || types.Count == 0
            ? []
            : types.Distinct().ToArray();

        // 条件先落成非空局部变量再进表达式树：SqlSugar 对可空主键的比较不如对 int 的直接相等可靠
        var hasCategory = categoryId is not null;
        var categoryValue = categoryId ?? 0;

        // SQL 侧向两侧各放宽一秒做预筛，精确边界判定留在下面（理由见 LocalDay.PrefilterMargin）
        var prefilterFloor = fromUtc - LocalDay.PrefilterMargin;
        var prefilterCeiling = toUtc + LocalDay.PrefilterMargin;

        var rows = await db.Queryable<TransactionEntry>()
            .LeftJoin<Transaction>((entry, tx) => entry.TransactionId == tx.Id)
            .Where((entry, tx) => tx.AccountSetId == accountSetId)
            .Where((entry, tx) => tx.OccurredAt >= prefilterFloor && tx.OccurredAt < prefilterCeiling)
            .WhereIF(typeFilter.Length > 0, (entry, tx) => typeFilter.Contains(tx.Type))
            .WhereIF(hasCategory, (entry, tx) => tx.CategoryId == categoryValue)
            .Select((entry, tx) => new CounterpartyUsageRow
            {
                TransactionId = tx.Id,
                Type = tx.Type,
                AccountId = entry.AccountId,
                Direction = entry.Direction,
                OccurredAt = tx.OccurredAt,
            })
            .ToListAsync(cancellationToken);

        // 按账户收集**交易主键**而不是直接累加行数：一笔交易恒有借贷两条明细，
        // 数行数会把每一次记账都计成 2 次。用集合去重后取大小，才符合「笔数」的口径。
        var transactionIdsByAccount = new Dictionary<int, HashSet<int>>();
        foreach (var row in rows)
        {
            // 预筛多取回的两段窗：用真正的 DateTime 再判一次，只保留确实落在半开区间内的行
            if (row.OccurredAt < fromUtc || row.OccurredAt >= toUtc)
            {
                continue;
            }

            // 期初余额没有「主账户」这一概念（PrimaryDirection 返回 null），不参与对手方统计
            if (row.Type.PrimaryDirection() is not { } primaryDirection)
            {
                continue;
            }

            // 只数对手方那一侧：主账户那一行是「我把钱记到哪个账户」，与「钱从哪来」无关
            if (row.Direction == primaryDirection)
            {
                continue;
            }

            // 他人不可见的个人账户不会成为候选，统计它既无用也不该外泄其存在
            if (!visibleNames.ContainsKey(row.AccountId))
            {
                continue;
            }

            if (!transactionIdsByAccount.TryGetValue(row.AccountId, out var transactionIds))
            {
                transactionIds = [];
                transactionIdsByAccount[row.AccountId] = transactionIds;
            }

            transactionIds.Add(row.TransactionId);
        }

        return
        [
            .. transactionIdsByAccount
                .Select(pair => new CounterpartyUsageCount(pair.Key, pair.Value.Count))
                // 笔数降序；笔数相同按账户主键升序，保证同一份数据两次请求的次序一致
                .OrderByDescending(item => item.UsageCount)
                .ThenBy(item => item.AccountId),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CategoryUsageCount>> ListCategoryUsageAsync(
        int accountSetId,
        IReadOnlyCollection<TransactionType>? types,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        var typeFilter = types is null || types.Count == 0
            ? []
            : types.Distinct().ToArray();

        // SQL 侧向两侧各放宽一秒做预筛，精确边界判定留在下面（理由见 LocalDay.PrefilterMargin）
        var prefilterFloor = fromUtc - LocalDay.PrefilterMargin;
        var prefilterCeiling = toUtc + LocalDay.PrefilterMargin;

        // 查**交易头**而不是明细：分类就挂在交易头上，一笔交易只该计一次；联表明细会把
        // 一笔交易数成两条（借贷各一行），与实际「记录数」的口径不符。
        // 分类为空的交易不在 SQL 里排除，而在下面连同窗口边界一起在内存里判掉：
        // 可空列的 `!= null` 在 SqlSugar 的表达式树里翻译行为不如 int 比较确定，
        // 而这里要的是严格正确，不是少读几行。
        var rows = await db.Queryable<Transaction>()
            .Where(tx => tx.AccountSetId == accountSetId)
            .Where(tx => tx.OccurredAt >= prefilterFloor && tx.OccurredAt < prefilterCeiling)
            .WhereIF(typeFilter.Length > 0, tx => typeFilter.Contains(tx.Type))
            .Select(tx => new CategoryUsageRow
            {
                Type = tx.Type,
                CategoryId = tx.CategoryId,
                OccurredAt = tx.OccurredAt,
            })
            .ToListAsync(cancellationToken);

        var counts = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            // 预筛多取回的两段窗：用真正的 DateTime 再判一次，只保留确实落在半开区间内的行
            if (row.OccurredAt < fromUtc || row.OccurredAt >= toUtc)
            {
                continue;
            }

            // 未分类没有对应候选，不参与排序
            if (row.CategoryId is not { } categoryId)
            {
                continue;
            }

            // 期初余额不是用户记的账（PrimaryDirection 返回 null），不参与统计
            if (row.Type.PrimaryDirection() is null)
            {
                continue;
            }

            counts[categoryId] = counts.GetValueOrDefault(categoryId) + 1;
        }

        return
        [
            .. counts
                .Select(pair => new CategoryUsageCount(pair.Key, pair.Value))
                // 笔数降序；笔数相同按分类主键升序，保证同一份数据两次请求的次序一致
                .OrderByDescending(item => item.UsageCount)
                .ThenBy(item => item.CategoryId),
        ];
    }

    /// <inheritdoc />
    public async Task<EntryCategoryTotals> ListCategoryTotalsAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        // 可见账户先按账户服务取回，再收窄出「本币种 + 公共 / 本人个人 + 钱账户」这一组。
        // 管理员在这里**不**沿用「可见即统计」：首页的按天记录按用户分行，分类占比必须与它同一口径，
        // 否则管理员看到的饼图里会混进其他成员的个人支出。
        var targetIds = await ResolveFlowAccountIdsAsync(
            accountSetId,
            userId,
            isAdmin,
            currencyCode,
            cancellationToken);

        if (targetIds.Length == 0)
        {
            return new EntryCategoryTotals([], []);
        }

        var flowTypes = new[] { TransactionType.Income, TransactionType.Expense };

        // SQL 侧向两侧各放宽一秒做预筛，精确边界判定留在下面（理由见 LocalDay.PrefilterMargin）。
        // 上界是半开区间：次月 1 日 0 点属于下个月。
        var prefilterFloor = fromUtc - LocalDay.PrefilterMargin;
        var prefilterCeiling = toUtc + LocalDay.PrefilterMargin;

        // 分组投影带上 direction：收入与支出的「主账户明细」方向不同（借 / 贷），
        // 而 SQL 里写「按类型取不同方向」的 OR 条件对 SqlSugar 的翻译不友好；
        // 先把 (类型, 方向, 分类) 都聚合出来，再在内存里按 PrimaryDirection 留下主账户那一组。
        // 这不会把行数放大：方向只有两个取值，分组数至多是「两类 × 两向 × 分类数」。
        var aggregates = await BuildFlowQuery(
                accountSetId, targetIds, prefilterFloor, prefilterCeiling, flowTypes, [])
            .GroupBy((entry, tx) => new { tx.Type, entry.Direction, tx.CategoryId })
            .Select((entry, tx) => new CategoryAggregateRow
            {
                Type = tx.Type,
                Direction = entry.Direction,
                CategoryId = tx.CategoryId,
                Total = SqlFunc.AggregateSum(entry.Amount),
            })
            .ToListAsync(cancellationToken);

        // 预筛多取回的两段窗（各一秒宽）：下界之前、上界及之后。SQL 的日期比较不依赖
        // 文本小数位（见 LocalDay.PrefilterMargin），这里再用真正的 DateTime 判一次，
        // 只把确实落在区间外的行减掉。
        var boundaryRows = await BuildFlowQuery(
                accountSetId, targetIds, prefilterFloor, prefilterCeiling, flowTypes, [])
            .Where((entry, tx) =>
                (tx.OccurredAt >= prefilterFloor && tx.OccurredAt < fromUtc) ||
                (tx.OccurredAt >= toUtc && tx.OccurredAt < prefilterCeiling))
            .Select((entry, tx) => new CategoryBoundaryRow
            {
                Type = tx.Type,
                Direction = entry.Direction,
                CategoryId = tx.CategoryId,
                Amount = entry.Amount,
                OccurredAt = tx.OccurredAt,
            })
            .ToListAsync(cancellationToken);

        var totals = new Dictionary<(TransactionType Type, int? CategoryId), decimal>();
        foreach (var row in aggregates)
        {
            if (row.Type.PrimaryDirection() != row.Direction)
            {
                continue;
            }

            totals[(row.Type, row.CategoryId)] = row.Total;
        }

        foreach (var row in boundaryRows)
        {
            if (row.Type.PrimaryDirection() != row.Direction)
            {
                continue;
            }

            // 理论上这两段窗都在区间外；此处再判一次是因为 SQLite 的日期是文本，
            // 预筛窗口本身也可能把恰好落在边界上的行多取回来。
            if (row.OccurredAt >= fromUtc && row.OccurredAt < toUtc)
            {
                continue;
            }

            var key = (row.Type, row.CategoryId);
            totals[key] = totals.GetValueOrDefault(key) - row.Amount;
        }

        var categoryIds = totals
            .Where(pair => pair.Key.CategoryId.HasValue && pair.Value != 0)
            .Select(pair => pair.Key.CategoryId!.Value)
            .Distinct()
            .ToArray();
        var categoryNames = await ResolveCategoryNamesAsync(categoryIds, cancellationToken);

        // 分类行缺失（正常不会发生：分类只软删除）时并入「未分类」，
        // 与 QueryAsync 只下发「主键与名称同生同灭」的分类保持同一呈现口径。
        var resolved = new Dictionary<(TransactionType Type, int? CategoryId), decimal>();
        foreach (var (key, amount) in totals)
        {
            if (amount == 0)
            {
                continue;
            }

            var categoryId = key.CategoryId is { } id && categoryNames.ContainsKey(id) ? id : (int?)null;
            var resolvedKey = (key.Type, categoryId);
            resolved[resolvedKey] = resolved.GetValueOrDefault(resolvedKey) + amount;
        }

        return new EntryCategoryTotals(
            ToCategoryTotals(TransactionType.Income, resolved, categoryNames),
            ToCategoryTotals(TransactionType.Expense, resolved, categoryNames));
    }

    /// <inheritdoc />
    public async Task<EntryDailyFlows> ListDailyFlowsAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        DateTime fromUtc,
        DateTime toUtc,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        var targetIds = await ResolveFlowAccountIdsAsync(
            accountSetId,
            userId,
            isAdmin,
            currencyCode,
            cancellationToken);

        if (targetIds.Length == 0)
        {
            return new EntryDailyFlows([]);
        }

        var flowTypes = new[] { TransactionType.Income, TransactionType.Expense };

        // SQL 侧向两侧各放宽一秒做预筛，精确边界判定留在下面（理由见 LocalDay.PrefilterMargin）。
        // 上界是半开区间：次月 1 日 0 点属于下个月。
        var prefilterFloor = fromUtc - LocalDay.PrefilterMargin;
        var prefilterCeiling = toUtc + LocalDay.PrefilterMargin;

        // 不在这里按「类型 + 方向」分组求和：按日分组要先把 UTC 时刻折算成**本地日**，
        // 那一步只有 C# 侧的 LocalDay.DateOf 能保证口径（SQL 的日期函数各有各的时区约定）。
        // 取回的是**主账户那一条明细**的候选行（每笔交易至多一行符合主方向），量级是「本月交易笔数」，
        // 不是「本月全库明细」，月报表的规模下可以接受。
        var rows = await BuildFlowQuery(
                accountSetId, targetIds, prefilterFloor, prefilterCeiling, flowTypes, [])
            .Select((entry, tx) => new DailyFlowRow
            {
                Type = tx.Type,
                Direction = entry.Direction,
                OccurredAt = tx.OccurredAt,
                Amount = entry.Amount,
            })
            .ToListAsync(cancellationToken);

        var totalsByDay = new Dictionary<DateTime, (decimal Income, decimal Expense)>();
        foreach (var row in rows)
        {
            // 一笔交易恒有借贷两条明细，只有方向等于类型主方向的那一条代表这笔交易；
            // 另一条落在对手方账户上，计进来会把同一笔钱数两遍。
            if (row.Type.PrimaryDirection() != row.Direction)
            {
                continue;
            }

            // 预筛多取回的两段窗：下界之前、上界及之后。SQL 的日期比较不依赖文本小数位
            // （见 LocalDay.PrefilterMargin），这里再用真正的 DateTime 判一次。
            if (row.OccurredAt < fromUtc || row.OccurredAt >= toUtc)
            {
                continue;
            }

            var day = LocalDay.DateOf(row.OccurredAt, timeZone);
            var current = totalsByDay.GetValueOrDefault(day);
            totalsByDay[day] = row.Type == TransactionType.Income
                ? (current.Income + row.Amount, current.Expense)
                : (current.Income, current.Expense + row.Amount);
        }

        return new EntryDailyFlows(
        [
            .. totalsByDay
                .OrderBy(pair => pair.Key)
                .Select(pair => new EntryDailyFlow(
                    pair.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    pair.Value.Income,
                    pair.Value.Expense,
                    pair.Value.Income - pair.Value.Expense)),
        ]);
    }

    /// <inheritdoc />
    public async Task<EntryDailyReport> ListDailyReportAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        DateTime fromUtc,
        DateTime toUtc,
        TimeZoneInfo timeZone,
        IReadOnlyCollection<int>? accountIds,
        IReadOnlyCollection<int>? tagIds,
        CancellationToken cancellationToken = default)
    {
        var primary = await LoadPrimaryReportRowsAsync(
            accountSetId,
            userId,
            isAdmin,
            currencyCode,
            fromUtc,
            toUtc,
            accountIds,
            tagIds,
            cancellationToken);

        if (primary.Count == 0)
        {
            return EmptyDailyReport();
        }

        var totalsByDay = new Dictionary<DateTime, (decimal Income, decimal Expense)>();
        foreach (var row in primary)
        {
            var day = LocalDay.DateOf(row.OccurredAt, timeZone);
            var current = totalsByDay.GetValueOrDefault(day);
            totalsByDay[day] = row.Type == TransactionType.Income
                ? (current.Income + row.Amount, current.Expense)
                : (current.Income, current.Expense + row.Amount);
        }

        return new EntryDailyReport(
            ToDailyFlows(totalsByDay),
            await BuildCategoryTotalsAsync(primary, cancellationToken),
            await BuildTagTotalsAsync(primary, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<EntryMonthlyReport> ListMonthlyReportAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        DateTime fromUtc,
        DateTime toUtc,
        TimeZoneInfo timeZone,
        IReadOnlyCollection<int>? accountIds,
        IReadOnlyCollection<int>? tagIds,
        CancellationToken cancellationToken = default)
    {
        var primary = await LoadPrimaryReportRowsAsync(
            accountSetId,
            userId,
            isAdmin,
            currencyCode,
            fromUtc,
            toUtc,
            accountIds,
            tagIds,
            cancellationToken);

        if (primary.Count == 0)
        {
            return EmptyMonthlyReport();
        }

        var totalsByMonth = new Dictionary<DateTime, (decimal Income, decimal Expense)>();
        foreach (var row in primary)
        {
            // 本地日由 LocalDay 统一折算，再用它的年月拼出「本月 1 日」当作分组键：
            // 月是日的粗粒度，两处口径因此不可能分叉（SQL 的日期函数各有各的时区约定，不参与）。
            var day = LocalDay.DateOf(row.OccurredAt, timeZone);
            var month = new DateTime(day.Year, day.Month, 1);
            var current = totalsByMonth.GetValueOrDefault(month);
            totalsByMonth[month] = row.Type == TransactionType.Income
                ? (current.Income + row.Amount, current.Expense)
                : (current.Income, current.Expense + row.Amount);
        }

        return new EntryMonthlyReport(
            ToMonthlyFlows(totalsByMonth),
            await BuildCategoryTotalsAsync(primary, cancellationToken),
            await BuildTagTotalsAsync(primary, cancellationToken));
    }

    /// <summary>
    /// 取回「真正落在区间内、且是主账户那一条」的候选明细行。
    /// </summary>
    /// <param name="accountSetId">账套主键。</param>
    /// <param name="userId">当前用户主键。</param>
    /// <param name="isAdmin">是否为系统管理员。</param>
    /// <param name="currencyCode">只统计该币种的账户。</param>
    /// <param name="fromUtc">起始时刻（UTC，含）。</param>
    /// <param name="toUtc">结束时刻（UTC，不含）。</param>
    /// <param name="accountIds">账户筛选；省略或空集合即不限。</param>
    /// <param name="tagIds">标签筛选；省略或空集合即不限。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>主方向且落在区间内的明细行；无可统计账户或没有符合的行时为空列表。</returns>
    /// <remarks>
    /// 日报表与月报表共用这一份取数：可见性、币种、标签筛选与时间窗边界只能有一份实现，
    /// 否则两页的「同一段时间」迟早会算出不同的数字。
    /// </remarks>
    private async Task<List<ReportFlowRow>> LoadPrimaryReportRowsAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyCollection<int>? accountIds,
        IReadOnlyCollection<int>? tagIds,
        CancellationToken cancellationToken)
    {
        // 目标账户：先取「本币种 + 公共 / 本人个人 + 钱账户」，再与请求的账户主键**求交**。
        // 求交而不是报错：不可见账户、其他币种账户、往来账户都被静默剔除，交集为空就是
        // 「这些账户上没有任何可统计的收支」，返回空结果而不是 400——与 QueryAsync 同一取舍，
        // 报错会让 accountIds 变成探测他人账户的探针。
        var targetIds = await ResolveFlowAccountIdsAsync(
            accountSetId,
            userId,
            isAdmin,
            currencyCode,
            cancellationToken);

        if (accountIds is { Count: > 0 })
        {
            var requested = accountIds.ToHashSet();
            targetIds = [.. targetIds.Where(requested.Contains)];
        }

        if (targetIds.Length == 0)
        {
            return [];
        }

        var tagFilter = tagIds is null || tagIds.Count == 0
            ? []
            : tagIds.Distinct().ToArray();

        var flowTypes = new[] { TransactionType.Income, TransactionType.Expense };

        // SQL 侧向两侧各放宽一秒做预筛，精确边界判定留在下面（理由见 LocalDay.PrefilterMargin）。
        // 上界是半开区间：结束日期的次日 0 点属于区间之外。
        var prefilterFloor = fromUtc - LocalDay.PrefilterMargin;
        var prefilterCeiling = toUtc + LocalDay.PrefilterMargin;

        // 一次取回候选行，三份聚合都从这一批派生：口径天然一致，不存在「折线有、饼图没有」。
        // 与 ListDailyFlowsAsync 同样取**主账户那一条明细**的候选，量级是「区间内交易笔数」。
        var rows = await BuildFlowQuery(
                accountSetId, targetIds, prefilterFloor, prefilterCeiling, flowTypes, tagFilter)
            .Select((entry, tx) => new ReportFlowRow
            {
                TransactionId = tx.Id,
                Type = tx.Type,
                Direction = entry.Direction,
                CategoryId = tx.CategoryId,
                OccurredAt = tx.OccurredAt,
                Amount = entry.Amount,
            })
            .ToListAsync(cancellationToken);

        // 只留下「主账户那一条、且真正落在区间内」的行：一笔交易恒有借贷两条明细，
        // 另一条落在对手方账户上，计进来会把同一笔钱数两遍。
        var primary = new List<ReportFlowRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Type.PrimaryDirection() != row.Direction)
            {
                continue;
            }

            if (row.OccurredAt < fromUtc || row.OccurredAt >= toUtc)
            {
                continue;
            }

            primary.Add(row);
        }

        return primary;
    }

    /// <summary>
    /// 由主方向明细行聚合出「按分类」的收入与支出合计。
    /// </summary>
    /// <param name="rows">已收窄为「主账户那一条、落在区间内」的明细行。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>收入侧与支出侧各一份分类合计，按金额降序。</returns>
    /// <remarks>
    /// 日报表与月报表共用：分类维度的归集规则（一个分类、缺失并入「未分类」）只此一份。
    /// </remarks>
    private async Task<EntryCategoryTotals> BuildCategoryTotalsAsync(
        IReadOnlyList<ReportFlowRow> rows,
        CancellationToken cancellationToken)
    {
        var categoryTotals = new Dictionary<(TransactionType Type, int? CategoryId), decimal>();
        foreach (var row in rows)
        {
            var categoryKey = (row.Type, row.CategoryId);
            categoryTotals[categoryKey] = categoryTotals.GetValueOrDefault(categoryKey) + row.Amount;
        }

        var categoryIds = categoryTotals
            .Where(pair => pair.Key.CategoryId.HasValue)
            .Select(pair => pair.Key.CategoryId!.Value)
            .Distinct()
            .ToArray();
        var categoryNames = await ResolveCategoryNamesAsync(categoryIds, cancellationToken);

        // 分类行缺失（正常不会发生：分类只软删除）时并入「未分类」，
        // 与 ListCategoryTotalsAsync 保持同一呈现口径。
        var resolvedCategories = new Dictionary<(TransactionType Type, int? CategoryId), decimal>();
        foreach (var (key, amount) in categoryTotals)
        {
            var categoryId = key.CategoryId is { } id && categoryNames.ContainsKey(id) ? id : (int?)null;
            var resolvedKey = (key.Type, categoryId);
            resolvedCategories[resolvedKey] = resolvedCategories.GetValueOrDefault(resolvedKey) + amount;
        }

        return new EntryCategoryTotals(
            ToCategoryTotals(TransactionType.Income, resolvedCategories, categoryNames),
            ToCategoryTotals(TransactionType.Expense, resolvedCategories, categoryNames));
    }

    /// <summary>
    /// 把内存里的按日合计整理成按日期升序的对外列表。
    /// </summary>
    /// <param name="totalsByDay">本地日 → （收入合计, 支出合计）。</param>
    /// <returns>按日期升序的按日收支；两侧金额恒为正，净额才带符号。</returns>
    private static EntryDailyFlow[] ToDailyFlows(
        IReadOnlyDictionary<DateTime, (decimal Income, decimal Expense)> totalsByDay) =>
        [.. totalsByDay
            .OrderBy(pair => pair.Key)
            .Select(pair => new EntryDailyFlow(
                pair.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                pair.Value.Income,
                pair.Value.Expense,
                pair.Value.Income - pair.Value.Expense))];

    /// <summary>
    /// 把内存里的按月合计整理成按月份升序的对外列表。
    /// </summary>
    /// <param name="totalsByMonth">本地月（该月 1 日）→ （收入合计, 支出合计）。</param>
    /// <returns>按月份升序的按月收支；两侧金额恒为正，净额才带符号。</returns>
    private static EntryMonthlyFlow[] ToMonthlyFlows(
        IReadOnlyDictionary<DateTime, (decimal Income, decimal Expense)> totalsByMonth) =>
        [.. totalsByMonth
            .OrderBy(pair => pair.Key)
            .Select(pair => new EntryMonthlyFlow(
                pair.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                pair.Value.Income,
                pair.Value.Expense,
                pair.Value.Income - pair.Value.Expense))];

    /// <summary>
    /// 由主方向明细行聚合出「按标签」的收入与支出合计。
    /// </summary>
    /// <param name="rows">已收窄为「主账户那一条、落在区间内」的明细行。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>收入侧与支出侧各一份标签合计，按金额降序。</returns>
    /// <remarks>
    /// **一笔交易挂多个标签时，其金额在每个标签下各计一次**（金额不摊分）：标签是「多值」维度，
    /// 分摊金额需要引入一个任意的舍入规则，而「这个标签下有多少钱」按原额计入才是用户能核对的。
    /// 代价是各标签金额之和可能大于区间收支合计，接口与页面都写明这一点。
    /// <para>
    /// 关联行按交易主键**分块**查询：一次 <c>IN</c> 带上万个主键会撞上 Sqlite 的 SQL 变量上限
    /// （默认 999 或 32766，取决于构建），区间长达一年时确实可能达到那个量级。
    /// </para>
    /// </remarks>
    private async Task<EntryTagTotals> BuildTagTotalsAsync(
        IReadOnlyList<ReportFlowRow> rows,
        CancellationToken cancellationToken)
    {
        var transactionIds = rows.Select(row => row.TransactionId).Distinct().ToArray();
        if (transactionIds.Length == 0)
        {
            return new EntryTagTotals([], []);
        }

        var tagIdsByTransaction = new Dictionary<int, List<int>>();
        foreach (var chunk in transactionIds.Chunk(TAG_LINK_CHUNK_SIZE))
        {
            var links = await db.Queryable<TransactionTag>()
                .Where(link => chunk.Contains(link.TransactionId))
                .Select(link => new ReportTagLinkRow
                {
                    TransactionId = link.TransactionId,
                    TagId = link.TagId,
                })
                .ToListAsync(cancellationToken);

            foreach (var link in links)
            {
                if (!tagIdsByTransaction.TryGetValue(link.TransactionId, out var linkedTagIds))
                {
                    linkedTagIds = [];
                    tagIdsByTransaction[link.TransactionId] = linkedTagIds;
                }

                linkedTagIds.Add(link.TagId);
            }
        }

        var allTagIds = tagIdsByTransaction.Values
            .SelectMany(ids => ids)
            .Distinct()
            .ToArray();

        // 标签名一次 IN 查询解析，**含已停用标签**：停用是「不再供新记账选择」，不是「历史上从未用过」。
        var tagNames = allTagIds.Length == 0
            ? new Dictionary<int, string>()
            : (await db.Queryable<Tag>()
                .Where(tag => allTagIds.Contains(tag.Id))
                .Select(tag => new TagNameRow { Id = tag.Id, Name = tag.Name })
                .ToListAsync(cancellationToken))
                .ToDictionary(row => row.Id, row => row.Name);

        var totals = new Dictionary<(TransactionType Type, int? TagId), decimal>();
        foreach (var row in rows)
        {
            if (!tagIdsByTransaction.TryGetValue(row.TransactionId, out var linked) || linked.Count == 0)
            {
                var untaggedKey = (row.Type, (int?)null);
                totals[untaggedKey] = totals.GetValueOrDefault(untaggedKey) + row.Amount;
                continue;
            }

            foreach (var tagId in linked.Distinct())
            {
                // 标签行缺失（正常不会发生：标签只软删除）时并入「未打标签」，
                // 与分类行缺失并入「未分类」同一口径。
                var resolvedId = tagNames.ContainsKey(tagId) ? tagId : (int?)null;
                var key = (row.Type, resolvedId);
                totals[key] = totals.GetValueOrDefault(key) + row.Amount;
            }
        }

        return new EntryTagTotals(
            ToTagTotals(TransactionType.Income, totals, tagNames),
            ToTagTotals(TransactionType.Expense, totals, tagNames));
    }

    /// <summary>把内存里的标签合计整理成某一方向的对外列表。</summary>
    /// <param name="type">收入或支出。</param>
    /// <param name="totals">(类型, 标签) → 金额；未打标签为 <c>null</c>。</param>
    /// <param name="tagNames">标签主键 → 名称（含已停用标签）。</param>
    /// <returns>按金额降序排列的标签合计。</returns>
    /// <remarks>
    /// 金额相同时按标签主键升序；未打标签没有主键，在**同额**时排最后——
    /// 与 <see cref="ToCategoryTotals"/> 对「未分类」的处理逐条相同。
    /// </remarks>
    private static EntryTagTotal[] ToTagTotals(
        TransactionType type,
        IReadOnlyDictionary<(TransactionType Type, int? TagId), decimal> totals,
        IReadOnlyDictionary<int, string> tagNames) =>
        [.. totals
            .Where(pair => pair.Key.Type == type)
            .Select(pair => new EntryTagTotal(
                pair.Key.TagId,
                pair.Key.TagId is { } id ? tagNames.GetValueOrDefault(id) : null,
                pair.Value))
            .OrderByDescending(item => item.Amount)
            .ThenBy(item => item.TagId.HasValue ? 0 : 1)
            .ThenBy(item => item.TagId)];

    /// <summary>空日报表（无目标账户、无任何发生额时直接给出，不必再查库）。</summary>
    /// <returns>三份聚合都为空的日报表结果。</returns>
    private static EntryDailyReport EmptyDailyReport() =>
        new([], new EntryCategoryTotals([], []), new EntryTagTotals([], []));

    /// <summary>空月报表（无目标账户、无任何发生额时直接给出，不必再查库）。</summary>
    /// <returns>三份聚合都为空的月报表结果。</returns>
    private static EntryMonthlyReport EmptyMonthlyReport() =>
        new([], new EntryCategoryTotals([], []), new EntryTagTotals([], []));

    /// <summary>
    /// 取「本账套、本币种、公共 / 本人个人、资金 / 负债」这一组账户主键。
    /// </summary>
    /// <param name="accountSetId">账套主键。</param>
    /// <param name="userId">当前用户主键。</param>
    /// <param name="isAdmin">是否为系统管理员。</param>
    /// <param name="currencyCode">只取该币种的账户。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>目标账户主键（去重）；一个都没有时为空数组。</returns>
    /// <remarks>
    /// **管理员在这里不沿用「可见即统计」**：首页的按天记录按用户分行，分类构成与月报表必须与它
    /// 同一口径，否则管理员看到的数字里会混进其他成员的个人收支。
    /// <para>
    /// 抽出来是为了让「分类合计」与「按日合计」共用同一份口径：两处各写一遍，
    /// 迟早漂移成「饼图里有一类、折线里却没有」——这正是本服务在别处反复避免的第二份真源。
    /// </para>
    /// <para>
    /// 账户类型判定用 <see cref="AccountTypeExtensions.IsMoneyAccount"/> 且发生在**内存里的列表**上：
    /// SqlSugar 不翻译扩展方法，该谓词不能写进查询表达式树（同 ResolveVisibleAccountsAsync 的取舍）。
    /// </para>
    /// </remarks>
    private async Task<int[]> ResolveFlowAccountIdsAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        string currencyCode,
        CancellationToken cancellationToken)
    {
        var visible = await accounts.ListByAccountSetAsync(
            accountSetId,
            userId,
            isAdmin,
            includeInactive: true,
            cancellationToken);

        return
        [
            .. visible
                .Where(item => item.Account.Type.IsMoneyAccount())
                .Where(item => string.Equals(
                    item.Account.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
                .Where(item => item.Account.Scope == AccountScope.Public
                    || (item.Account.Scope == AccountScope.Personal
                        && item.Account.OwnerUserId == userId))
                .Select(item => item.Account.Id)
                .Distinct(),
        ];
    }

    /// <summary>
    /// 构造「收入 / 支出分类合计」的基础查询：联表 + 账套 / 账户过滤 + 类型与时间窗。
    /// </summary>
    /// <param name="accountSetId">账套主键。</param>
    /// <param name="targetIds">目标账户主键（已收窄为本币种、公共 / 本人个人、钱账户）。</param>
    /// <param name="floor">预筛下界（含）。</param>
    /// <param name="ceiling">预筛上界（不含）。</param>
    /// <param name="types">要统计的交易类型（调用方固定为收入 + 支出）。</param>
    /// <param name="tagIds">标签筛选集；**空数组表示不限标签**（任一命中，用 EXISTS 表达）。</param>
    /// <returns>每次调用**新建**的查询对象。</returns>
    /// <remarks>
    /// 与 <see cref="BuildBaseQuery"/> 分开：那条查询还带账户多选与可空的上下界，
    /// 本查询的其余条件都是固定的，混用会把两种形状的差异藏进可选参数里。
    /// <para>
    /// **标签条件同样用相关子查询、不联表**：一笔交易可以挂多个标签，联进来会让
    /// 「按日 / 按分类」的聚合把同一笔金额数两遍（与 <see cref="BuildBaseQuery"/> 同一理由）。
    /// </para>
    /// </remarks>
    private ISugarQueryable<TransactionEntry, Transaction> BuildFlowQuery(
        int accountSetId,
        int[] targetIds,
        DateTime floor,
        DateTime ceiling,
        TransactionType[] types,
        int[] tagIds) =>
        db.Queryable<TransactionEntry>()
            .LeftJoin<Transaction>((entry, tx) => entry.TransactionId == tx.Id)
            .Where((entry, tx) => tx.AccountSetId == accountSetId && targetIds.Contains(entry.AccountId))
            .Where((entry, tx) => types.Contains(tx.Type))
            .Where((entry, tx) => tx.OccurredAt >= floor && tx.OccurredAt < ceiling)
            .WhereIF(
                tagIds.Length > 0,
                (entry, tx) => SqlFunc.Subqueryable<TransactionTag>()
                    .Where(link => link.TransactionId == tx.Id && tagIds.Contains(link.TagId))
                    .Any());

    /// <summary>把内存里的分类合计整理成某一方向的对外列表。</summary>
    /// <param name="type">收入或支出。</param>
    /// <param name="totals">(类型, 分类) → 金额；分类已解析过、未分类为 <c>null</c>。</param>
    /// <param name="categoryNames">分类主键 → 名称（含已停用分类）。</param>
    /// <returns>按金额降序排列的分类合计。</returns>
    /// <remarks>
    /// 金额相同时按分类主键升序；未分类没有主键，在**同额**时排最后。
    /// 不把未分类强制排到末尾：如果它确实是金额最大的一类，排第一才是如实呈现。
    /// </remarks>
    private static EntryCategoryTotal[] ToCategoryTotals(
        TransactionType type,
        IReadOnlyDictionary<(TransactionType Type, int? CategoryId), decimal> totals,
        IReadOnlyDictionary<int, string> categoryNames) =>
        [.. totals
            .Where(pair => pair.Key.Type == type)
            .Select(pair => new EntryCategoryTotal(
                pair.Key.CategoryId,
                pair.Key.CategoryId is { } id ? categoryNames.GetValueOrDefault(id) : null,
                pair.Value))
            .OrderByDescending(item => item.Amount)
            .ThenBy(item => item.CategoryId.HasValue ? 0 : 1)
            .ThenBy(item => item.CategoryId)];

    /// <summary>
    /// 取本次请求的可见账户，并拆出**钱账户**主键集。
    /// </summary>
    /// <param name="accountSetId">账套主键。</param>
    /// <param name="userId">当前用户主键。</param>
    /// <param name="isAdmin">是否为系统管理员；管理员可见该账套内的全部账户。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>账户名映射（含往来账户）与钱账户主键集。</returns>
    /// <remarks>
    /// **抽出来是为了让两个调用方共用同一份可见性判据**：<see cref="QueryAsync"/> 与
    /// <see cref="ListSummariesAsync"/> 都要回答「哪些账户上的账算数」，各写一份迟早漂移成
    /// 「明细里看不见、摘要候选里却选得到」——这正是本服务在别处反复避免的那种第二个真源。
    /// <para>
    /// 两个返回值对同一份可见账户集的用法**口径并不相同**，故拆成两个集合而不是给调用方一个列表：
    /// </para>
    /// <para>
    /// 一、**账户名的来源**取全部可见账户（**含往来账户**）。往来账户必须留在这里：它要在
    /// 「现金 → 老王」这类行的**对手方列**上显示名字。若把它一并删掉，<c>ResolveCounterpartiesAsync</c>
    /// 会走「不在 <c>nameById</c> 里 → 查类型」的分支，命中 <c>Contact</c> ≠ <c>Ledger</c>
    /// 而落到 <see cref="CounterpartyKind.Hidden"/>，界面把「—」渲染到对手方列——
    /// 等于把用户自己的往来账户伪装成不可见账户（Hidden 是权限结论，不是「我不呈现它」）。
    /// </para>
    /// <para>
    /// 二、**明细行的过滤依据**只取钱账户（资金/负债）。本页回答的是「钱动在哪个账户」，
    /// 而往来账户记的是「谁欠谁」而不是「钱放在哪」——它上面的明细是另一本账，不在本页呈现
    /// （同一条依据也是转账两端的限制，定义见 <see cref="AccountTypeExtensions.IsMoneyAccount"/>）。
    /// 它的余额与来往由账户管理页承担。
    /// </para>
    /// <para>
    /// 过滤发生在**内存里的列表**上：SqlSugar 不翻译扩展方法 <see cref="AccountTypeExtensions.IsMoneyAccount"/>，
    /// 该谓词不能写进查询表达式树（同 <c>AccountService</c> 里那处枚举字面量）。
    /// </para>
    /// <para>
    /// <c>includeInactive</c> 恒为 true：账户是软删除，停用账户上的历史明细仍然查得到（见接口注释）。
    /// </para>
    /// </remarks>
    private async Task<(IReadOnlyDictionary<int, string> NameById, int[] MoneyIds)> ResolveVisibleAccountsAsync(
        int accountSetId,
        int userId,
        bool isAdmin,
        CancellationToken cancellationToken)
    {
        var visible = await accounts.ListByAccountSetAsync(
            accountSetId,
            userId,
            isAdmin,
            includeInactive: true,
            cancellationToken);

        var nameById = visible.ToDictionary(item => item.Account.Id, item => item.Account.Name);

        var moneyIds = visible
            .Where(item => item.Account.Type.IsMoneyAccount())
            .Select(item => item.Account.Id)
            .ToArray();

        return (nameById, moneyIds);
    }

    /// <summary>构造基础查询：联表 + 账套与账户过滤 + 时间区间。</summary>
    /// <param name="accountSetId">账套主键。</param>
    /// <param name="targetIds">
    /// 目标账户主键（必然已与**钱账户集**求交，故只含资金/负债账户）。
    /// </param>
    /// <param name="hasFrom">是否限制下界。</param>
    /// <param name="fromValue">下界（含）。</param>
    /// <param name="hasTo">是否限制上界。</param>
    /// <param name="toValue">上界（含）。</param>
    /// <param name="tagIds">标签筛选集；**空数组表示不限标签**（与 <paramref name="targetIds"/> 不同，
    /// 后者空数组是不可达状态——调用方在它为空时就返回空页了）。</param>
    /// <param name="types">交易类型筛选集；**空数组表示不限类型**（同 <paramref name="tagIds"/>）。</param>
    /// <returns>每次调用**新建**的查询对象。</returns>
    /// <remarks>
    /// 每次新建而非复用：计数与分页取数用的是两份互不干扰的查询。
    /// <para>
    /// 时间条件写在**父交易的业务发生时间**上（<see cref="Transaction.OccurredAt"/>）：
    /// 不是落库时间，也不是明细上的字段——明细刻意没有自己的时间列。
    /// </para>
    /// <para>
    /// **标签条件用相关子查询，不用联表**：一笔交易可以挂多个标签，把
    /// <see cref="TransactionTag"/> 联进来会让一笔多标签的交易在结果里**出现多行**
    /// （每个标签一行），于是 <c>CountAsync</c> 得到的总数比真正渲染的行数大，
    /// 页数也跟着说谎——而本页的口径是「total 与真正渲染的行数恒等」（见 #46 对明细行过滤的注释）。
    /// <c>EXISTS</c> 形式的子查询只判有无、不产生行，这个口径不受标签个数影响。
    /// </para>
    /// <para>
    /// 匹配语义是「**任一命中**」而不是「全部命中」：多选标签的常规意图是「这几类我都想看看」。
    /// </para>
    /// <para>
    /// **类型条件写交易的 <c>type</c> 列，与时间条件同一张表**：明细没有自己的类型列，
    /// 「这笔是不是收入」是整笔的属性。数组 <c>Contains</c> 走的是与账户筛选同一条
    /// <c>IN</c> 通道（那边是 <c>int[]</c> 对 <c>int</c> 列，此处是枚举数组对枚举列）——
    /// 该形式已在 Sqlite 上端到端验证（<c>types=Income</c> 单传、重复传参、与 <c>accountIds</c> 并用的
    /// 「且」关系均如期），**但 PostgreSql 未实测**；若某天在别的库上翻译失败（表现为运行期抛异常
    /// 或条件被吞掉），**退回「先把集合折成 <c>int[]</c>、再与 <c>(int)tx.Type</c> 比较」这一形式**，
    /// 不得改成先查出匹配主键再 <c>Contains</c>：那会把整个账套的交易主键捞进内存。
    /// </para>
    /// </remarks>
    private ISugarQueryable<TransactionEntry, Transaction> BuildBaseQuery(
        int accountSetId,
        int[] targetIds,
        bool hasFrom,
        DateTime fromValue,
        bool hasTo,
        DateTime toValue,
        int[] tagIds,
        TransactionType[] types) =>
        db.Queryable<TransactionEntry>()
            .LeftJoin<Transaction>((entry, tx) => entry.TransactionId == tx.Id)
            .Where((entry, tx) => tx.AccountSetId == accountSetId && targetIds.Contains(entry.AccountId))
            .WhereIF(hasFrom, (entry, tx) => tx.OccurredAt >= fromValue)
            .WhereIF(hasTo, (entry, tx) => tx.OccurredAt <= toValue)
            .WhereIF(types.Length > 0, (entry, tx) => types.Contains(tx.Type))
            .WhereIF(
                tagIds.Length > 0,
                (entry, tx) => SqlFunc.Subqueryable<TransactionTag>()
                    .Where(link => link.TransactionId == tx.Id && tagIds.Contains(link.TagId))
                    .Any());

    /// <summary>
    /// 解析本页每条明细的对手方。
    /// </summary>
    /// <param name="rows">本页明细。</param>
    /// <param name="nameById">
    /// 可见账户主键到名称的映射（**含往来账户**：对手方列要显示「老王」这样的名字）。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>明细主键到对手方描述的映射。</returns>
    /// <remarks>
    /// 对手方定义为**同一交易中方向相反的第一条明细**（按明细主键升序）。
    /// 当前每笔交易恰有借贷两条明细，故对手方唯一；若将来出现多明细交易，本处以「取首条」给出确定答案，
    /// 而不是造出一个多对多的对手方列表——那需要的是另一种界面，不是本方法悄悄扩大返回值。
    /// <para>
    /// 只查本页交易涉及的明细（行数受页大小约束），且对不可见对手方**只取主键与类型、不取名称**：
    /// 判断「它是账本账户还是他人的个人账户」需要类型，而呈现它们则必须什么也不给。
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, Counterparty>> ResolveCounterpartiesAsync(
        IReadOnlyList<EntryRow> rows,
        IReadOnlyDictionary<int, string> nameById,
        CancellationToken cancellationToken)
    {
        var transactionIds = rows.Select(row => row.TransactionId).Distinct().ToArray();
        if (transactionIds.Length == 0)
        {
            return new Dictionary<int, Counterparty>();
        }

        var siblings = await db.Queryable<TransactionEntry>()
            .Where(entry => transactionIds.Contains(entry.TransactionId))
            .Select(entry => new SiblingEntry
            {
                EntryId = entry.Id,
                TransactionId = entry.TransactionId,
                AccountId = entry.AccountId,
                Direction = entry.Direction,
            })
            .ToListAsync(cancellationToken);

        var byTransaction = siblings
            .GroupBy(entry => entry.TransactionId)
            .ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.EntryId).ToArray());

        // 先在内存里定出每行明细的对手方账户主键，再统一去查「不可见对手方」的类型——
        // 避免在循环里逐行查库（N+1）。
        var counterpartyAccountByEntry = new Dictionary<int, int>();
        var unresolvedAccountIds = new HashSet<int>();

        foreach (var row in rows)
        {
            if (!byTransaction.TryGetValue(row.TransactionId, out var group))
            {
                continue;
            }

            var counterparty = group.FirstOrDefault(candidate => candidate.Direction != row.Direction);
            if (counterparty is null)
            {
                continue;
            }

            counterpartyAccountByEntry[row.EntryId] = counterparty.AccountId;

            if (!nameById.ContainsKey(counterparty.AccountId))
            {
                unresolvedAccountIds.Add(counterparty.AccountId);
            }
        }

        // 仅取主键与类型：名称对不可见对手方一律不外泄。
        // 无不可见对手方时不查库（本页可能全部对手方都可见，那是常态）。
        var hiddenTypes = new Dictionary<int, AccountType>();
        if (unresolvedAccountIds.Count > 0)
        {
            var hiddenAccounts = await db.Queryable<Account>()
                .Where(account => unresolvedAccountIds.Contains(account.Id))
                .Select(account => new HiddenAccount { Id = account.Id, Type = account.Type })
                .ToListAsync(cancellationToken);

            hiddenTypes = hiddenAccounts.ToDictionary(row => row.Id, row => row.Type);
        }

        var result = new Dictionary<int, Counterparty>();
        foreach (var row in rows)
        {
            if (!counterpartyAccountByEntry.TryGetValue(row.EntryId, out var counterpartyAccountId))
            {
                result[row.EntryId] = new Counterparty(CounterpartyKind.None, null, null);
                continue;
            }

            if (nameById.TryGetValue(counterpartyAccountId, out var name))
            {
                result[row.EntryId] = new Counterparty(CounterpartyKind.Account, counterpartyAccountId, name);
                continue;
            }

            // 不可见：只区分「系统账本账户」与「其余不可见账户」。账本账户是每账套至多一个的系统自有账户、
            // 其存在性已在 README 公开，故单独一档不构成信息披露；他人个人账户则连主键都不给。
            var kind = hiddenTypes.TryGetValue(counterpartyAccountId, out var type) && type == AccountType.Ledger
                ? CounterpartyKind.Ledger
                : CounterpartyKind.Hidden;

            result[row.EntryId] = new Counterparty(kind, null, null);
        }

        return result;
    }

    /// <summary>
    /// 批量取本页交易用到的分类名称。
    /// </summary>
    /// <param name="rows">本页明细。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>分类主键到名称的映射；本页无分类时为空字典。</returns>
    /// <remarks>
    /// **查名称而不是随投影联表带出**：给 <see cref="BuildBaseQuery"/> 再挂一张表会让它变成三表联查，
    /// 而那条查询的别名一致性本就脆弱（见 <c>QueryAsync</c> 中关于 <c>MergeTable()</c> 的注释）。
    /// 分类名是纯粹的查表，用一次 <c>IN</c> 查询批量取回即可，代价与页大小同阶。
    /// <para>
    /// **不过滤 <see cref="Category.IsActive"/>**：停用是「不再出现在记账候选里」，
    /// 不是「历史上从未用过」。给历史明细隐藏分类名，等于让用户的旧账凭空少了一列。
    /// </para>
    /// <para>
    /// 本页一条分类都没有时不查库：那是常态（分类是可选的）。
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, string>> ResolveCategoryNamesAsync(
        IReadOnlyList<EntryRow> rows,
        CancellationToken cancellationToken)
    {
        var categoryIds = rows
            .Where(row => row.CategoryId.HasValue)
            .Select(row => row.CategoryId!.Value)
            .Distinct()
            .ToArray();

        return await ResolveCategoryNamesAsync(categoryIds, cancellationToken);
    }

    /// <summary>
    /// 批量取给定分类主键的名称。
    /// </summary>
    /// <param name="categoryIds">分类主键集合；空集合时不查库。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>分类主键到名称的映射；查不到的主键不出现在映射里。</returns>
    /// <remarks>
    /// 与按明细行取名的重载共用这一段：明细页按「本页出现的分类」取，分类占比按「聚合出的分类」取，
    /// 两者只是**主键的来源**不同，查询与「含停用分类」的口径必须逐字一致。
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, string>> ResolveCategoryNamesAsync(
        IReadOnlyCollection<int> categoryIds,
        CancellationToken cancellationToken)
    {
        if (categoryIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        var ids = categoryIds as int[] ?? [.. categoryIds];

        var categories = await db.Queryable<Category>()
            .Where(category => ids.Contains(category.Id))
            .Select(category => new CategoryName { Id = category.Id, Name = category.Name })
            .ToListAsync(cancellationToken);

        return categories.ToDictionary(row => row.Id, row => row.Name);
    }

    /// <summary>
    /// 批量取本页交易挂着的标签。
    /// </summary>
    /// <param name="rows">本页明细。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>交易主键到其标签列表的映射；不带标签的交易**不出现在映射里**（调用方按空列表处理）。</returns>
    /// <remarks>
    /// 与 <see cref="ResolveCategoryNamesAsync(IReadOnlyList{EntryRow}, CancellationToken)"/> 同一取舍：
    /// **查名称而不是随投影联表带出**——
    /// 给 <see cref="BuildBaseQuery"/> 再挂一张表会让它变成三表联查，且标签是多值的，
    /// 联表会像标签筛选那样把行数乘开。一次 <c>IN</c> 查询批量取回，代价与页大小同阶。
    /// <para>
    /// **不过滤 <see cref="Tag.IsActive"/>**：停用是「不再出现在候选里」，
    /// 不是「历史上从未用过」。给历史明细隐藏标签名，等于让用户的旧账凭空少了这一层标注
    /// （与分类名同一口径）。
    /// </para>
    /// <para>
    /// 排序在**内存里按关联行主键**做：SqlSugar 在投影后的联表查询上做 <c>OrderBy</c>
    /// 会撞上别名一致性检查（与 <c>QueryAsync</c> 里 <c>MergeTable()</c> 那段注释同一问题），
    /// 而这里的数据量受页大小约束，排序代价可以忽略。
    /// 按关联行主键（而非标签名或标签主键）升序 = **用户当初提交标签的次序**，
    /// 界面上标签的先后与记账时填的一致。
    /// </para>
    /// <para>
    /// 本页一笔交易都没挂标签时不查库：那是常态（标签是可选的）。
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<EntryTag>>> ResolveTagsAsync(
        IReadOnlyList<EntryRow> rows,
        CancellationToken cancellationToken)
    {
        var transactionIds = rows.Select(row => row.TransactionId).Distinct().ToArray();
        if (transactionIds.Length == 0)
        {
            return new Dictionary<int, IReadOnlyList<EntryTag>>();
        }

        // 标签名取的是关联**指向的那条标签行**的当前名字（改名后历史明细自动显示新名字），
        // 而不是把名字冗余在关联行上——关联行刻意只有两个主键（见 TransactionTag 的类头注释）
        var links = await db.Queryable<TransactionTag>()
            .LeftJoin<Tag>((link, tag) => link.TagId == tag.Id)
            .Where((link, tag) => transactionIds.Contains(link.TransactionId))
            .Select((link, tag) => new EntryTagLink
            {
                LinkId = link.Id,
                TransactionId = link.TransactionId,
                TagId = link.TagId,
                Name = tag.Name,
            })
            .ToListAsync(cancellationToken);

        return links
            // 标签行缺失（外键未被数据库强制，且本系统只软删除标签、正常不会有）时静默跳过该关联行：
            // 造不出名字的标签对界面毫无意义，而 Name 为 null 的标签会渲染成一片空白
            .Where(link => !string.IsNullOrEmpty(link.Name))
            .OrderBy(link => link.LinkId)
            .GroupBy(link => link.TransactionId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<EntryTag>)[.. group.Select(link => new EntryTag(link.TagId, link.Name))]);
    }

    /// <summary>空页（无匹配明细，或目标账户集为空时直接给出，不必查库）。</summary>
    /// <param name="page">页码。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <returns>条目为空、总数为 0 的一页。</returns>
    private static EntryQueryPage EmptyPage(int page, int pageSize) => new([], 0, page, pageSize);

    /// <summary>
    /// 分页查询的投影结果。
    /// </summary>
    /// <remarks>
    /// 用具名类型而非匿名类型：它要跨越两个方法（取数与对手方解析），匿名类型无法作为参数类型声明。
    /// **必须是可写属性的类**而非位置记录——SqlSugar 的 <c>Select</c> 靠属性赋值而非构造参数映射。
    /// </remarks>
    private sealed class EntryRow
    {
        /// <summary>明细主键。</summary>
        public int EntryId { get; set; }

        /// <summary>所属交易主键。</summary>
        public int TransactionId { get; set; }

        /// <summary>挂靠账户主键。</summary>
        public int AccountId { get; set; }

        /// <summary>借贷方向。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>金额（恒正）。</summary>
        public decimal Amount { get; set; }

        /// <summary>业务发生时间（UTC）。</summary>
        public DateTime OccurredAt { get; set; }

        /// <summary>交易摘要。</summary>
        public string Summary { get; set; } = string.Empty;

        /// <summary>交易备注。</summary>
        public string? Remark { get; set; }

        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>交易分类主键；未分类时为 <c>null</c>。</summary>
        public int? CategoryId { get; set; }
    }

    /// <summary>
    /// 历史摘要聚合的投影结果。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="EntryRow"/> 同为**可写属性的类**而非位置记录：SqlSugar 的 <c>Select</c>
    /// 靠属性赋值而非构造参数映射（分组投影里的聚合函数尤其如此）。
    /// </remarks>
    private sealed class SummaryAggregateRow
    {
        /// <summary>摘要原文。</summary>
        public string Summary { get; set; } = string.Empty;

        /// <summary>该摘要最近一次的业务发生时间（UTC）。</summary>
        public DateTime LastUsedAt { get; set; }

        /// <summary>该摘要被用过的**笔数**（不是明细行数）。</summary>
        public int UsageCount { get; set; }
    }

    /// <summary>
    /// 对手方使用频次统计的候选行投影。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="EntryRow"/> 同为**可写属性的类**而非位置记录：SqlSugar 的 <c>Select</c>
    /// 靠属性赋值而非构造参数映射。投影保留方向与类型，是为了在内存里按
    /// <see cref="TransactionTypeExtensions.PrimaryDirection"/> 判出哪一行才是对手方。
    /// </remarks>
    private sealed class CounterpartyUsageRow
    {
        /// <summary>所属交易主键（按账户去重用）。</summary>
        public int TransactionId { get; set; }

        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>该条明细挂靠的账户主键。</summary>
        public int AccountId { get; set; }

        /// <summary>借贷方向。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>业务发生时间（UTC），用于精确修正预筛边界。</summary>
        public DateTime OccurredAt { get; set; }
    }

    /// <summary>
    /// 分类使用频次统计的候选行投影。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="EntryRow"/> 同为**可写属性的类**而非位置记录：SqlSugar 的 <c>Select</c>
    /// 靠属性赋值而非构造参数映射。投影保留类型，是为了在内存里排除期初余额
    /// （<see cref="TransactionTypeExtensions.PrimaryDirection"/> 为 <c>null</c>）。
    /// </remarks>
    private sealed class CategoryUsageRow
    {
        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>交易分类主键；未分类时为 <c>null</c>。</summary>
        public int? CategoryId { get; set; }

        /// <summary>业务发生时间（UTC），用于精确修正预筛边界。</summary>
        public DateTime OccurredAt { get; set; }
    }

    /// <summary>
    /// 分类合计的分组投影结果。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="EntryRow"/> 同为**可写属性的类**而非位置记录：SqlSugar 的 <c>Select</c>
    /// 靠属性赋值而非构造参数映射。
    /// </remarks>
    private sealed class CategoryAggregateRow
    {
        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>借贷方向；只保留与类型主方向一致的那一组。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>分类主键；未分类时为 <c>null</c>。</summary>
        public int? CategoryId { get; set; }

        /// <summary>该分组的发生额合计。</summary>
        public decimal Total { get; set; }
    }

    /// <summary>
    /// 按日聚合的候选行投影。
    /// </summary>
    /// <remarks>
    /// **投影到 C# 再按本地日分组**，而不是在 SQL 里 <c>GROUP BY</c>：本地日依赖部署所在地的时区，
    /// 只有 <see cref="LocalDay.DateOf"/> 能保证与结算的日界口径一致。取回的粒度是
    /// 「本月每笔交易的主方向明细」（预筛窗口内），不是全库明细，月报表的规模下不构成负担。
    /// <para>
    /// 与 <see cref="EntryRow"/> 同为**可写属性的类**而非位置记录：SqlSugar 的 <c>Select</c>
    /// 靠属性赋值而非构造参数映射。
    /// </para>
    /// </remarks>
    private sealed class DailyFlowRow
    {
        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>借贷方向；只保留与类型主方向一致的行。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>业务发生时间（UTC）；分组前折算成本地日。</summary>
        public DateTime OccurredAt { get; set; }

        /// <summary>发生额，恒为正；方向由 <see cref="Direction"/> 与 <see cref="Type"/> 表达。</summary>
        public decimal Amount { get; set; }
    }

    /// <summary>
    /// 日报表的候选行投影：一笔交易的「主账户方向」明细。
    /// </summary>
    /// <remarks>
    /// 比 <see cref="DailyFlowRow"/> 多带 <see cref="TransactionId"/> 与 <see cref="CategoryId"/>：
    /// 本投影同时支撑按日、按分类与按标签三份聚合，故它必须足以回答这三个问题。
    /// 与既有投影一样是**可写属性的类**而非位置记录——SqlSugar 的 <c>Select</c> 靠属性赋值映射。
    /// </remarks>
    private sealed class ReportFlowRow
    {
        /// <summary>所属交易主键（按标签归集时用来查关联行）。</summary>
        public int TransactionId { get; set; }

        /// <summary>交易类型（收入或支出）。</summary>
        public TransactionType Type { get; set; }

        /// <summary>借贷方向；只保留与类型主方向一致的行。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>交易分类主键；未分类时为 <c>null</c>。</summary>
        public int? CategoryId { get; set; }

        /// <summary>业务发生时间（UTC）；按日归集前折算成本地日。</summary>
        public DateTime OccurredAt { get; set; }

        /// <summary>发生额，恒为正；方向由 <see cref="Direction"/> 与 <see cref="Type"/> 表达。</summary>
        public decimal Amount { get; set; }
    }

    /// <summary>交易标签关联的查询结果（只取两个主键）。</summary>
    private sealed class ReportTagLinkRow
    {
        /// <summary>所属交易主键。</summary>
        public int TransactionId { get; set; }

        /// <summary>标签主键。</summary>
        public int TagId { get; set; }
    }

    /// <summary>标签名称的查询结果（只取主键与名称）。</summary>
    /// <remarks>
    /// 与 <see cref="CategoryName"/> 形状相同却单列一类：两者查的是不同的表，
    /// 借用一个类名会让「这个字典装的是分类还是标签」在阅读时失去唯一的答案。
    /// </remarks>
    private sealed class TagNameRow
    {
        /// <summary>标签主键。</summary>
        public int Id { get; set; }

        /// <summary>标签名称。</summary>
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>边界修正查询的投影结果（预筛多取回的行）。</summary>
    private sealed class CategoryBoundaryRow
    {
        /// <summary>交易类型。</summary>
        public TransactionType Type { get; set; }

        /// <summary>借贷方向。</summary>
        public EntryDirection Direction { get; set; }

        /// <summary>分类主键；未分类时为 <c>null</c>。</summary>
        public int? CategoryId { get; set; }

        /// <summary>明细金额（恒正）。</summary>
        public decimal Amount { get; set; }

        /// <summary>业务发生时间（UTC），用于精确判定是否真的落在区间外。</summary>
        public DateTime OccurredAt { get; set; }
    }

    /// <summary>同笔交易的兄弟明细（用于定位对手方）。</summary>
    private sealed class SiblingEntry
    {
        /// <summary>明细主键。</summary>
        public int EntryId { get; set; }

        /// <summary>所属交易主键。</summary>
        public int TransactionId { get; set; }

        /// <summary>挂靠账户主键。</summary>
        public int AccountId { get; set; }

        /// <summary>借贷方向。</summary>
        public EntryDirection Direction { get; set; }
    }

    /// <summary>不可见对手方账户的查询结果（只取主键与类型）。</summary>
    private sealed class HiddenAccount
    {
        /// <summary>账户主键。</summary>
        public int Id { get; set; }

        /// <summary>账户类型。</summary>
        public AccountType Type { get; set; }
    }

    /// <summary>分类名称的查询结果（只取主键与名称）。</summary>
    private sealed class CategoryName
    {
        /// <summary>分类主键。</summary>
        public int Id { get; set; }

        /// <summary>分类名称。</summary>
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>标签关联的查询结果（关联行主键 + 交易主键 + 标签主键与名称）。</summary>
    /// <remarks>
    /// <see cref="LinkId"/> 只在内存里当排序键用，不会出现在 <see cref="EntryTag"/> 里——
    /// 界面上标签的先后已由列表次序表达，再给一个主键只会诱使调用方自己排序。
    /// <para>
    /// <see cref="Name"/> 声明为非空 <c>string</c>：SqlSugar 的 <c>Select</c> 靠属性赋值，
    /// 左联未命中时会写入 <c>null</c>，故调用方仍须判空（见 <c>ResolveTagsAsync</c>）。
    /// </para>
    /// </remarks>
    private sealed class EntryTagLink
    {
        /// <summary>关联行主键（仅用于排序）。</summary>
        public int LinkId { get; set; }

        /// <summary>所属交易主键。</summary>
        public int TransactionId { get; set; }

        /// <summary>标签主键。</summary>
        public int TagId { get; set; }

        /// <summary>标签名称。</summary>
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>对手方描述。</summary>
    /// <param name="Kind">可见性档位。</param>
    /// <param name="AccountId">账户主键；仅 <see cref="CounterpartyKind.Account"/> 时有值。</param>
    /// <param name="Name">账户名称；仅 <see cref="CounterpartyKind.Account"/> 时有值。</param>
    private sealed record Counterparty(CounterpartyKind Kind, int? AccountId, string? Name);
}
