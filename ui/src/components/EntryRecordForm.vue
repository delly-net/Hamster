<script setup lang="ts">
/**
 * 记账表单：被「收入」「支出」「转账」三个入口页共用，`mode` 决定记的是哪一种。
 *
 * 三个入口的记账逻辑完全相同（拉币种与账户、校验、提交、提示、时间换算），差异只有几处文案、
 * 账户候选范围与「对手方是否必填」，故收敛在一个组件里；三个页面各自是独立文件，
 * 使路由切换必然重新挂载——否则同一组件被多条路由复用时实例会被复用，
 * 用户已填的金额与摘要会残留到另一种记账上。
 *
 * 颜色也随类型走：根元素标 `data-entry-mode`，`base.css` 的类型主题色别名层据此把
 * `--entry-color*`（绿/红/蓝）折好，提交按钮与成功提示直接取用。故本组件没有一处
 * 「哪种 mode 用哪种颜色」的分支——颜色定义只有一个地方，就是 `base.css`。
 *
 * 表单字段自上而下的顺序是「币种 → 主账户 → 分类 → 摘要 → 对手方账户 → 金额 → 发生时间 → 标签 → 备注」，
 * 其中前几项是联动的：
 * - **币种在最前**：它是其余字段的筛选条件，先定币种才能给出该币种的账户候选。
 *   换币种会清空两个账户选择——留着上一个币种选好的账户，提交必然撞上后端的跨币种校验。
 * - **主账户**（收入账户 / 支出账户 / 转出账户）：必须从候选中选定，**不接受不存在的名字**
 *   （`freeText: false`）——记到不存在的账户上没有意义。提交成功后它与币种**保留不变**，
 *   其余字段清空（见 `resetFieldsAfterSubmit`）。
 * - **分类**：可留空（即「未分类」），也可输入一个不存在的名字——后端会在当前账套内自动创建它。
 *   它与币种无关（换币种不清空），也不区分收入/支出/转账，故不参与上面那套联动。
 *   候选按**本页记账类型近 30 天的使用笔数**倒序（见 `loadCategoryUsage`）。
 *   它排在主账户之后：选定分类会收窄对手方候选的排序范围（见下一条）。
 * - **摘要**：自由文本，但**可以从历史摘要里选一条再改**——候选是本账套内**本页这一种类型**
 *   用过的摘要（去重、按最近使用倒序），由 `SummarySearchSelect` 呈现，选中后仍可继续编辑。
 *   它与上面几个候选的差别在于**候选的缺失不削弱可用性**：摘要任何文本都合法、也不创建任何记录，
 *   取不到候选只是少了一条捷径，故失败提示不占 `errorMessage`（见 `loadSummaryOptions`）。
 * - **对手方账户**（来源账户 / 目标账户 / 转入账户）：**类型随记账类型收敛**——
 *   收入/支出只含往来账户，转账只含资金/负债。收支可留空，也可输入一个不存在的名字
 *   （`freeText: true`）：留空表示「款项来自/去往账套之外」，后端会落到该币种的系统账本账户；
 *   填了不存在的名字则由后端自动创建为个人往来账户（天然满足类型约束）。
 *   候选按**最近 30 天内的使用频次**倒序（本页记账类型、账户作为对手方出现的笔数；
 *   选了分类只数该分类，未选分类不限分类），见 `loadCounterpartyUsage`。
 * - **标签**：可选、**可多个**、**不设上限**。与分类一样接受候选之外的新名字（后端自动创建），
 *   与分类的差别只有两处：基数（多值）与提交形状（`tagIds` + `tagNames` **两份合并**，
 *   而分类是「有主键就不传名字」的二选一）。同样与币种无关、不区分收入/支出/转账。
 *
 * 候选数据（账户、分类、标签与摘要）的生命周期与本表单的字段是两件事：字段在复位时清空
 * （提交成功后保留币种与主账户，见 `resetFieldsAfterSubmit`），而**候选缓存**在提交成功后处理：
 * 账户候选**原地刷新**（`refreshAccountsAfterSubmit`）——不先清空，保留的主账户仍命中候选，
 * 「当前余额」行全程显示并在响应后更新为新值；分类、标签与摘要候选作废——一笔交易还可能按名
 * 新建往来账户、分类与标签，留着旧候选就是拿记账前的数回答「这笔钱从哪出」；摘要候选同理：
 * 刚记下的那句话大概率还没进候选，留着旧的那一份就是拿记账前的写法回答「上次是怎么写的」。
 * 作废后不立即重拉，由下一次需要候选时补上（见 `onFormFocusIn`）；币种缓存不参与，理由见
 * `loadMutableDictionaries`。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { ApiError } from '@/api/http'
import AccountSearchSelect from '@/components/AccountSearchSelect.vue'
import CategorySearchSelect from '@/components/CategorySearchSelect.vue'
import RecentEntryList from '@/components/RecentEntryList.vue'
import SummarySearchSelect from '@/components/SummarySearchSelect.vue'
import TagMultiSelect from '@/components/TagMultiSelect.vue'
import { useAccountSetsStore } from '@/stores/accountSets'
import {
  CONTACT_ACCOUNT_TYPES,
  MONEY_ACCOUNT_TYPES,
  useAccountsStore,
} from '@/stores/accounts'
import { useCategoriesStore } from '@/stores/categories'
import { useCurrenciesStore } from '@/stores/currencies'
import { RECENT_SAME_TYPE_LIMIT, useEntriesStore } from '@/stores/entries'
import {
  sortTagsByUsage,
  splitTagRefs,
  tagUsageBasisFor,
  useTagsStore,
  type TagRef,
} from '@/stores/tags'
import {
  TRANSACTION_MODE_META,
  useTransactionsStore,
  type RecordableTransactionType,
} from '@/stores/transactions'

const props = defineProps<{
  /** 记账类型：`Income` 收入 / `Expense` 支出 / `Transfer` 转账。 */
  mode: RecordableTransactionType
}>()

/** 是否在记一笔转账。转账的几处差异都由它分支。 */
const isTransfer = computed(() => props.mode === 'Transfer')

/** 当前记账类型的文案与账户角色；表在 store 里，改账弹窗共用同一份。 */
const meta = computed(() => TRANSACTION_MODE_META[props.mode])

const accountSets = useAccountSetsStore()
const accountsStore = useAccountsStore()
const currenciesStore = useCurrenciesStore()
const categoriesStore = useCategoriesStore()
const tagsStore = useTagsStore()
const transactionsStore = useTransactionsStore()
const entriesStore = useEntriesStore()

/** `YYYY-MM-DDTHH:mm`，`<input type="datetime-local">` 的原生取值格式。 */
const DATE_TIME_PATTERN = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})$/

/** 分类名最大长度，与后端 `Category.Name` 的列长一致。前端拦一道只是为了少一次往返。 */
const CATEGORY_NAME_MAX_LENGTH = 32

/**
 * 账户候选处于「提交后原地刷新失败、已被清空、尚未补拉」的空窗时，两个账户字段的占位文案。
 *
 * 空窗里候选为空**不等于**「没有可用账户」——账户好端端地在库里，只是刷新失败后这份缓存被清空。
 * 沿用「当前币种下没有可用账户」会在界面上说一句不实的话，而用户对着这一行字无从分辨
 * （同 #57 的分界：`Hidden` 是**权限**结论，不是「我不呈现它」）。
 */
const ACCOUNTS_RELOADING_PLACEHOLDER = '正在加载账户…'

/** 分类候选处于同一空窗时的占位文案；理由同 {@link ACCOUNTS_RELOADING_PLACEHOLDER}。 */
const CATEGORIES_RELOADING_PLACEHOLDER = '正在加载分类…'

/** 标签候选处于同一空窗时的占位文案；理由同 {@link ACCOUNTS_RELOADING_PLACEHOLDER}。 */
const TAGS_RELOADING_PLACEHOLDER = '正在加载标签…'

/** 标签名最大长度，与后端 `Tag.Name` 的列长一致。前端拦一道只是为了少一次往返。 */
const TAG_NAME_MAX_LENGTH = 32

const errorMessage = ref('')
const notice = ref('')

/**
 * 分类、标签与摘要的候选缓存是否已被「提交成功」清空、尚未补拉。
 *
 * **账户不在此列**：账户候选改为提交后**原地刷新**（见 `refreshAccountsAfterSubmit`）——若在这里
 * 清空，保留下来的主账户在 `AccountSearchSelect` 的候选里找不到，「当前余额」行会随之消失。
 * 分类 / 标签 / 摘要仍按「清空与补拉分成两步」：清空是「不留旧值」的动作（见 `clearOptionCaches`），
 * 补拉发生在**下一次需要候选**的时候（见 `onFormFocusIn`），不塞进这笔提交里。
 * 空窗期由上面的占位常量如实表达。
 */
const optionsCleared = ref(false)

/**
 * 账户候选是否因「提交后原地刷新失败」而被清空、尚未补拉。
 *
 * 与 {@link optionsCleared} **分开表达是刻意的**：提交成功后分类 / 标签 / 摘要确实处于待补拉状态，
 * 但账户候选通常是**已刷新**的（只在前一步失败时才被清空）。两者混用会让账户占位在已刷新成功时
 * 仍说「正在加载账户…」——那又是一句不实的话。只有账户真正为空、等待补拉时它才为真。
 */
const accountsCleared = ref(false)

/** 补拉是否在途：`focusin` 可能连发，用它挡住重复请求。 */
const optionsReloading = ref(false)

/**
 * 补拉失败的说明；非空时与成功提示合并成同一条（见 `noticeText`）。
 *
 * 刻意与 `errorMessage` 分开：账已经记下了，那是既成事实，不能用「记账失败」的口气去说它；
 * 但也不静默——候选里的余额与账户可能不是最新，用户有权知道。
 */
const cacheNote = ref('')

/** 提示条文本：成功提示 +（补拉失败时）说明。两者皆空时不渲染这条提示。 */
const noticeText = computed(() =>
  [notice.value, cacheNote.value].filter((part) => part.length > 0).join(' '),
)

/** 选定的币种代码；为空串表示币种字典尚未加载或一个币种都没有。 */
const selectedCurrencyCode = ref('')

/** 主账户：文本与主键分开持有，理由见 `AccountSearchSelect` 的说明。 */
const primaryAccountId = ref<number | null>(null)
const primaryAccountText = ref('')

/** 对手方账户（收入页为「来源账户」，支出页为「目标账户」）。 */
const counterpartyAccountId = ref<number | null>(null)
const counterpartyAccountText = ref('')

/**
 * 对手方账户在最近 30 天内的使用频次（账户主键 → 交易笔数）。
 *
 * 只是**排序依据**：取不到时保持空 Map，候选按后端原序呈现（见 `loadCounterpartyUsage`）。
 */
const counterpartyUsage = ref<ReadonlyMap<number, number>>(new Map())

/**
 * 使用频次请求的序号。
 *
 * 分类一变就重取一次，而网络响应不一定按发出顺序到达；只让**最后一次**请求的结果落地，
 * 否则快速切换分类时旧分类的排序会覆盖新分类的排序——那是一次实打实的错序，不是「稍旧的数据」。
 */
let usageRequestSeq = 0

/**
 * 分类在最近 30 天内的使用频次（分类主键 → 交易笔数）。
 *
 * 只是**排序依据**：取不到时保持空 Map，候选按字典原序（主键升序）呈现（见 `loadCategoryUsage`）。
 * 与对手方的频次不同，这份统计不收窄任何条件——分类候选本身就是统计对象。
 */
const categoryUsage = ref<ReadonlyMap<number, number>>(new Map())

/**
 * 分类使用频次请求的序号。
 *
 * 它与对手方频次挂在同一批时机上（进页面、切账套、提交后），而账套切换与提交后的
 * 重取可能并发；只让**最后一次**请求的结果落地，避免旧账套的计数覆盖新账套的。
 */
let categoryUsageRequestSeq = 0

/**
 * 分类：可留空（即「未分类」，后端接受），也可输入一个尚不存在的名字。
 *
 * 与账户同样的两个 ref：从候选中点选时 `id` 有值，手工输入新名字时只有文本有值——
 * 那个名字会被后端自动创建为分类。分类**与币种无关**，故换币种时不随之清空。
 */
const categoryId = ref<number | null>(null)
const categoryText = ref('')

/**
 * 已选标签。
 *
 * **一个数组而不是「主键集 + 名字串」两个 ref**：界面上的已选标签是同一个集合，
 * 里面混着「已落库的（有真实主键）」与「刚敲下还没落库的（`NEW_TAG_ID`）」两种——把它们
 * 拆成两份状态，删掉一个芯片就要记得删两处，漏一处即出现「芯片没了、名字还跟着提交」。
 * 切分成接口要的两份载荷是**提交那一刻**的事，由 `splitTagRefs` 现算。
 */
const selectedTags = ref<TagRef[]>([])

/** 金额草稿。**声明为 `string`**：输入框用 `type="text"`，v-model 不转型，恒为字符串。 */
const draftAmount = ref('')
const draftOccurredAt = ref('')
const draftSummary = ref('')
const draftRemark = ref('')

/** 是否已选定账套；未选定时只提示、不渲染表单（记账必然落在某个账套内）。 */
const hasAccountSet = computed(() => accountSets.currentId !== null)

/** 记账类型的中文名，用于按钮与提示文案。 */
const modeLabel = computed(() => meta.value.label)

/**
 * 主账户的字段名：收入页叫「收入账户」，支出页叫「支出账户」，转账页叫「转出账户」。
 *
 * 名字随方向变而非统一叫「账户」：用户看到「收入账户」就知道这里是钱的**落点**，
 * 看到「转出账户」就知道这里是钱的**来处**，两个框的分工无需额外解释。
 */
const primaryLabel = computed(() => meta.value.primaryLabel)

/** 对手方账户的字段名：收入页为「来源账户」，支出页为「目标账户」，转账页为「转入账户」。 */
const counterpartyLabel = computed(() => meta.value.counterpartyLabel)

/** 可用币种；一个都没有时表单无从填起。 */
const currencyOptions = computed(() => currenciesStore.currencies)

/**
 * 主账户 / 转出账户的候选：当前账套内我可见的**启用**账户，**币种与所选币种一致**，
 * 且**恒为钱账户（资金/负债）**——三种记账类型口径一致，不按 mode 分支。
 *
 * 主账户是「这笔钱记到哪个账户」，与「谁欠谁」无关，故往来账户不在其列：记账人要记的是
 * 钱放在哪，而记到往来账户上的流水在「账目明细」页不呈现（那一页只呈现钱账户上的明细），
 * 记录当场就会变成查不到的一笔。判断依据与后端同一处（`MONEY_ACCOUNT_TYPES` ↔
 * `AccountTypeExtensions.IsMoneyAccount`）。
 *
 * 过滤是体验层的提前收敛，不是防线：真正的约束在后端（跨币种 400、明细页的行过滤）。
 * 不过滤的话，用户会先选中一个别的币种或往来类型的账户，提交时才被挡下、或记完才发现查不到。
 */
const primaryAccountOptions = computed(() =>
  accountsStore.accounts.filter(
    (account) =>
      account.currencyCode === selectedCurrencyCode.value &&
      MONEY_ACCOUNT_TYPES.includes(account.type),
  ),
)

/**
 * 对手方账户的候选：币种一致，类型**按记账类型分工**——收入/支出只含往来账户，
 * 转账只含钱账户（资金/负债）。
 *
 * 收入的对手方是「钱从谁来」，支出是「钱花给了谁」，记的都是谁欠谁：往来账户正是这个角色
 * （「支出 现金 → 老王」的对手方就是老王）。钱账户作为收支对手方，会把两个账户之间的挪动
 * 记成一笔收支，与转账混同，故不在收支的候选里。
 * 转账相反：钱在两处「钱」之间挪动，两端都必须是钱账户，往来账户不参与。
 *
 * 与后端同一口径：`AccountTypeExtensions.IsIncomeExpenseCounterparty` / `IsTransferAccount`；
 * 前端收敛候选只是体验层，后端还会拒绝绕过界面的请求（收支传非往来账户对手方 → 400）。
 *
 * 过滤之后按**近 30 天的使用频次**稳定降序（见 `loadCounterpartyUsage`）：经常作为这个分类的
 * 对手方出现的账户排在前面。频次取不到时原序不变——排序只是便利，不削弱「这些账户都可选」。
 */
const counterpartyOptions = computed(() => {
  const allowedTypes = isTransfer.value ? MONEY_ACCOUNT_TYPES : CONTACT_ACCOUNT_TYPES
  const candidates = accountsStore.accounts.filter(
    (account) =>
      account.currencyCode === selectedCurrencyCode.value &&
      allowedTypes.includes(account.type),
  )

  const usage = counterpartyUsage.value
  if (usage.size === 0) {
    return candidates
  }

  // 按最近 30 天作为对手方出现的笔数降序；没出现过的账户以 0 计。
  // `Array.prototype.sort` 自 ES2019 起保证稳定，故等值项（含全部为 0 的那一组）
  // 保持后端给出的原序，不会因为一次重排而随机跳动。
  return [...candidates].sort(
    (left, right) => (usage.get(right.id) ?? 0) - (usage.get(left.id) ?? 0),
  )
})

/**
 * 分类候选：当前账套内的**启用**分类（停用的不再供新记账选择），按**近 30 天的使用频次**稳定降序。
 *
 * 不做任何本地过滤——分类没有可见性维度，也不随币种变化，账套内的全量启用分类即是候选全集。
 * 过滤之后按**本页记账类型**近 30 天的交易笔数降序（见 `loadCategoryUsage`）：经常用的分类排在前面。
 * 频次取不到时原序不变——排序只是便利，不削弱「这些分类都可选」。
 */
const categoryOptions = computed(() => {
  const candidates = categoriesStore.categories
  const usage = categoryUsage.value
  if (usage.size === 0) {
    return candidates
  }

  // 按最近 30 天被用到的笔数降序；没出现过的分类以 0 计。
  // `Array.prototype.sort` 自 ES2019 起保证稳定，故等值项（含全部为 0 的那一组）
  // 保持后端给出的原序（主键升序），不会因为一次重排而随机跳动。
  return [...candidates].sort(
    (left, right) => (usage.get(right.id) ?? 0) - (usage.get(left.id) ?? 0),
  )
})

/**
 * 分类字段的提示文案。
 *
 * 空窗（缓存已被提交清空、尚未补拉）里候选为空是「尚未取回」而非「暂无分类」，
 * 故先判这一层，避免说一句不实的话。
 */
const categoryPlaceholder = computed(() =>
  optionsCleared.value
    ? CATEGORIES_RELOADING_PLACEHOLDER
    : categoryOptions.value.length === 0
      ? '暂无分类，可直接输入新分类名'
      : '可留空，或输入新分类名',
)

/**
 * 标签候选：当前账套内的**启用**标签（停用的不再供新记账选择），按使用次数倒序。
 *
 * 不做任何本地过滤——标签与分类同理，没有可见性维度，也不随币种变化。
 *
 * **排序依据跟随当前记账类型**（见 `tagUsageBasisFor`）：收入表单看收入次数、支出看支出次数、
 * 转账两类之和。排序是客户端做的，后端列表仍是建立先后（标签管理页要那个次序）；
 * `sortTagsByUsage` 返回新数组，不改 store 里的那一份。
 */
const tagOptions = computed(() =>
  sortTagsByUsage(tagsStore.tags, tagUsageBasisFor(props.mode)),
)

/**
 * 摘要候选：本账套内**本页这一种类型**用过的摘要（去重、按最近使用倒序）。
 *
 * 直接取 store 里的那一份：类型过滤与去重都在后端做（见 `loadSummaries`），
 * 本组件不筛——本地筛会筛出「另一种类型的摘要」，那正是候选按类型取的理由。
 * 尚未取回或已被提交作废时是**空数组**（不是「没有历史摘要」），此时输入框照常可用，
 * 只是没有可点的候选（同 `AccountSearchSelect` 对空候选的处理）。
 */
const summaryOptions = computed(() => entriesStore.summaryOptions ?? [])

/** 标签字段的提示文案；空窗分支的理由同 {@link categoryPlaceholder}。 */
const tagPlaceholder = computed(() =>
  optionsCleared.value
    ? TAGS_RELOADING_PLACEHOLDER
    : tagOptions.value.length === 0
      ? '暂无标签，可直接输入新标签名'
      : '可留空，或输入新标签名',
)

/** 主账户字段的提示文案；空窗分支看**账户专用**标记的理由见 {@link accountsCleared}。 */
const primaryPlaceholder = computed(() =>
  accountsCleared.value
    ? ACCOUNTS_RELOADING_PLACEHOLDER
    : primaryAccountOptions.value.length === 0
      ? `当前币种下没有可用账户`
      : '输入关键词筛选，从候选中选择',
)

/**
 * 对手方账户字段的提示文案。
 *
 * 转账下不再是「可留空」——两个真实账户之间才有转账，没有「账套之外」这一说。
 * 空窗分支（看账户专用标记，理由见 {@link accountsCleared}）对三种记账类型一视同仁，故写在最外层。
 */
const counterpartyPlaceholder = computed(() => {
  if (accountsCleared.value) {
    return ACCOUNTS_RELOADING_PLACEHOLDER
  }

  return isTransfer.value
    ? counterpartyOptions.value.length === 0
      ? '当前币种下没有可用账户'
      : '输入关键词筛选，从候选中选择'
    : '留空即账本账户（账套之外）'
})

/** 补零到两位。 */
function pad(value: number): string {
  return String(value).padStart(2, '0')
}

/**
 * 本地时区「此刻」，格式化为 `datetime-local` 的原生取值。
 *
 * **不得**用 `toISOString().slice(0, 16)`：那是 UTC 时刻，东八区会整体前移八小时。
 */
function nowLocalInput(): string {
  const now = new Date()
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}T${pad(now.getHours())}:${pad(now.getMinutes())}`
}

/**
 * 把 `datetime-local` 的本地时间文本转成 UTC 的 ISO 8601 时刻。
 *
 * 按 `YYYY-MM-DDTHH:mm` 拆段后用 `new Date(y, m - 1, d, h, min)` 构造——**这是本地时间**，
 * 再由 `toISOString()` 折成 UTC。直接 `new Date('2026-09-23T10:00')` 会按 UTC 解释该字符串，
 * 东八区下整体错位八小时。
 *
 * @param value 本地时间文本。
 * @returns UTC 时刻的 ISO 文本；文本不合法时返回 `null`。
 */
function toUtcIso(value: string): string | null {
  const matched = DATE_TIME_PATTERN.exec(value)
  if (matched === null) {
    return null
  }

  const year = Number(matched[1])
  const month = Number(matched[2])
  const day = Number(matched[3])
  const hour = Number(matched[4])
  const minute = Number(matched[5])
  if (![year, month, day, hour, minute].every(Number.isFinite)) {
    return null
  }

  const at = new Date(year, month - 1, day, hour, minute, 0, 0)
  return Number.isNaN(at.getTime()) ? null : at.toISOString()
}

/**
 * 解析金额输入。
 *
 * 先 `String(raw)` 归一入参类型：调用点都绑 `type="text"` 的字符串，但归一让本函数
 * 对任何入参都不抛异常（`AccountView.vue` 曾在 `raw.trim()` 上踩过非字符串入参的坑）。
 * 用 `Number()` + `Number.isFinite` 而非 `parseFloat`：后者对 `12abc` 会悄悄返回 `12`。
 *
 * @param raw 原始输入。
 * @returns 合法且大于 0 时返回金额，否则返回 `null`。
 */
function parseAmount(raw: unknown): number | null {
  const text = String(raw ?? '').trim()
  if (text.length === 0) {
    return null
  }

  const parsed = Number(text)
  if (!Number.isFinite(parsed) || parsed <= 0) {
    return null
  }

  return parsed
}

/**
 * 拉取**记账会改变的三份字典**：账户、分类与标签。
 *
 * 记账改变的事实正好都落在这三份字典上——一笔交易必然改变相关账户的余额，对手方按名新建时
 * 后端还会多出一个本账套的往来账户；分类与标签同样可能被后端按名自动创建。单独抽出来是因为它
 * 有两个触发时机、语义并不相同：
 * 1. 进入记账页 / 切换账套——连同币种一起拉齐（见 {@link loadOptions}）；
 * 2. 提交记账成功后分类 / 标签已被清空（账户通常在原地刷新中，只有刷新失败才被清空，见
 *    {@link refreshAccountsAfterSubmit}），下一次需要候选时补拉（见 {@link onFormFocusIn}）。
 * 两处若各写一份清单，迟早漂移成「补拉了账户、忘了标签」。
 *
 * **刻意不含币种**：它是全局字典，记账不会新建它；且它是账户候选的筛选前提（换币种要清空账户选择），
 * 清空它只会让币种下拉当场空白，与「币种回到默认值」的既有口径（#55）也相冲。
 *
 * @throws 未选择账套时后端返回 400；令牌失效或网络异常时抛出 `ApiError`。
 */
async function loadMutableDictionaries(): Promise<void> {
  await Promise.all([
    accountsStore.list(false),
    categoriesStore.list(false),
    tagsStore.list(false),
  ])
}

/** 拉取币种字典、记账可选的账户、分类与标签（都只要启用的）。 */
async function loadOptions(): Promise<boolean> {
  try {
    // 并发拉取：三者互不依赖（账户的币种过滤在前端做），串行只是白白多等几次往返
    await Promise.all([currenciesStore.loadActive(), loadMutableDictionaries()])
    // 账户候选刚整体取回，提交后刷新失败留下的「待补拉」标记随之清掉（进页面 / 切换账套都走这里）
    accountsCleared.value = false
    return true
  } catch (error) {
    errorMessage.value =
      error instanceof ApiError ? error.message : '加载币种、账户、分类与标签失败'
    return false
  }
}

/**
 * 复位表单：币种回到默认币种、**主账户留空**、对手方清空、分类与标签清空、时间回到此刻。
 *
 * **账户一律不预填第一个候选**（初始打开与点【重置】两处走本函数；提交成功后走
 * {@link resetFieldsAfterSubmit}，保留用户刚选过的账户——那条例外见该函数的说明）。
 * 账户是「这笔钱记到哪」的决定性信息，预填一个用户没有选过的账户，等于把一个默认值伪装成
 * 已经做过的决定——不察的人会把账记到并非本意的账户上，且这类错误在明细里与正常记账无从区分。
 * 空账户不会漏网：`submit()` 的「请选择{主账户}」在校验链里先于发请求，字段名还随记账类型变
 * （收入账户 / 支出账户 / 转出账户），用户点提交立刻知道缺什么；而 `AccountSearchSelect` 在
 * 关键词为空时列出**全部**候选，聚焦即见，清空并未削弱可发现性。
 *
 * 币种与账户两者口径不同**属刻意**：币种是账户候选的筛选前提（候选先按币种过滤），
 * 它本身不决定这笔钱记到哪，故仍回到默认币种。
 */
function resetFields(): void {
  selectedCurrencyCode.value = currenciesStore.defaultCode ?? currencyOptions.value[0]?.code ?? ''

  primaryAccountId.value = null
  primaryAccountText.value = ''

  counterpartyAccountId.value = null
  counterpartyAccountText.value = ''

  // 分类每笔重填：它是逐笔的语义（这一笔因何而发生），沿用上一笔与沿用上一笔金额同样危险
  categoryId.value = null
  categoryText.value = ''

  // 标签同理，且它比分类更不能沿用：一笔可以有多个标签，留着上一笔的那几个芯片
  // 极容易被当成「这一笔也是这些」而直接提交
  selectedTags.value = []

  draftAmount.value = ''
  draftOccurredAt.value = nowLocalInput()
  draftSummary.value = ''
  draftRemark.value = ''
}

/**
 * 提交成功后的复位：保留**币种与主账户**，其余字段按 {@link resetFields} 清空。
 *
 * **这不是「预填默认账户」**：#55 反对的是系统在用户没选过的情况下挑一个账户，而这里保留的
 * 是用户刚刚亲手选定、且刚刚据以记下这一笔的那个账户。连续记账时下一笔多半仍记到同一账户，
 * 每笔重选一次只是多一步；余额会随提交后的**账户候选原地刷新**而更新（见
 * `refreshAccountsAfterSubmit`），保留的只是「记到哪」，不是记账前的旧余额。
 *
 * **币种一并保留**：账户候选按币种筛选，只留账户、把币种退回默认，会让保留的账户落到
 * 另一种币种的候选之外，输入框里的名字与候选项当场对不上。
 *
 * 初始打开与【重置】仍走 {@link resetFields}，账户留空——那才是「不预填」的边界。
 */
function resetFieldsAfterSubmit(): void {
  const currencyCode = selectedCurrencyCode.value
  const accountId = primaryAccountId.value
  const accountText = primaryAccountText.value

  resetFields()

  selectedCurrencyCode.value = currencyCode
  primaryAccountId.value = accountId
  primaryAccountText.value = accountText
}

/**
 * 作废分类、标签与**摘要**的候选缓存。
 *
 * 记账成功后调用（**失败路径一律不调**：账没记下，缓存就不陈旧）。三个 store 的 `clear()`
 * 原本只有「退出登录 / 账套失效」一个调用方，此处是第二个，两处说的是同一件事——手上这份列表
 * 已不再是事实。
 *
 * **账户刻意不在此列**：清空账户会让保留下来的主账户在 `AccountSearchSelect` 的候选里找不到，
 * 「当前余额」行随之消失；而本次要求它保持显示并更新。账户改由
 * {@link refreshAccountsAfterSubmit} **原地刷新**（不先清空，新列表整体替换旧列表），只有刷新
 * 失败时才回落到这里的清空语义。
 *
 * **摘要候选同在此列**，理由与那两份字典同源：刚记下的那句话多半还没进候选，
 * 留着旧的那一份就是拿记账前的写法回答「上次是怎么写的」。它与那两份的差别只在存放位置
 * （明细 store 的槽而不是字典 store），故在此一并作废、由 `onFormFocusIn` 一并补拉
 * ——两处各写一份清单，迟早漂移成「补拉了分类与标签、忘了摘要」。
 *
 * 清空之后不在这里重拉：取回推迟到下一次需要候选时（{@link onFormFocusIn}）。选中项本身由
 * {@link resetFields} 清掉，故留在这里的只有「候选数据的来源」这一层。
 */
function clearOptionCaches(): void {
  categoriesStore.clear()
  tagsStore.clear()
  entriesStore.clearSummaryOptions()
  optionsCleared.value = true
  cacheNote.value = ''
}

/**
 * 提交成功后原地刷新账户候选，让保留下来的主账户显示更新后的余额。
 *
 * **不先 `clear()`**：`AccountSearchSelect` 的「当前余额」行只在选中的 id 命中候选时渲染
 * （`selectedAccount = options.find(...)`）。清空候选等于把这一行藏起来，而提交后主账户与币种
 * 刻意保留，余额正是接下来填金额时要看的东西。`accountsStore.list(false)` 用新列表**整体替换**
 * 旧列表，候选全程非空，响应回来即显示新余额。
 *
 * **不 await**：它挂在 `submit()` 的成功分支里，但只是后台补数；成功回执不该等一次账户列表。
 * 余额只来自服务端（`RecordedTransaction` 不含余额，余额是明细的有符号汇总），故除了重新取
 * `GET /api/accounts` 没有别的做法。
 *
 * **失败才回落到 #59 的清空语义**：清空候选、把 {@link accountsCleared} 置真，由下一次聚焦经
 * `onFormFocusIn` 补拉；说明进 `cacheNote`，不推翻「账已记下」这条成功提示。
 * 本函数**自行吞掉异常**——抛出去会被 `submit()` 捕获成「记账失败」，而账其实已经记下了。
 *
 * **竞态**：本请求在途时，聚焦补拉或切换账套可能已经成功替换了列表。此时本请求再失败，
 * 不得把那份**更新的**数据清掉——按引用判断列表是否已被替换，只有它还是发起时那一份才清空。
 */
async function refreshAccountsAfterSubmit(): Promise<void> {
  const before = accountsStore.accounts
  try {
    await accountsStore.list(false)
    accountsCleared.value = false
  } catch (error) {
    // 列表已被另一次成功请求替换，保留那份新数据；不要用一次更早的失败把它清掉
    if (accountsStore.accounts !== before) {
      return
    }

    accountsStore.clear()
    accountsCleared.value = true
    const reason = error instanceof ApiError ? error.message : '网络异常'
    cacheNote.value = `（账户余额刷新失败：${reason}，下次聚焦表单时会重试）`
  }
}

/**
 * 表单内任意控件获得焦点：若候选缓存处于「已被提交清空、尚未补拉」的状态，补拉一次。
 *
 * 触发判据有两份：分类 / 标签 / 摘要看 {@link optionsCleared}；账户看 {@link accountsCleared}
 * ——后者只在提交后的账户原地刷新失败时才为真，正常提交后账户候选是新的、无需再拉。
 *
 * 挂 `<form>` 上的 `focusin`（会冒泡）而不是给 `AccountSearchSelect` 加一个 emit——
 * 子组件不认识「缓存」这回事，它的契约只有「按关键词筛选候选」（#49），
 * 把父组件的取数时机塞进去会让那个契约变成两件事。
 *
 * **为什么必须补拉**：主账户候选恒为 `:free-text="false"`，候选空着就选不出账户，
 * 用户将在本页无法接着记下一笔。清空是「不留旧值」，不是「本页不再记账」。
 *
 * **失败不推翻成功提示**：账已经记下了，那是既成事实；说明只进 {@link cacheNote}。
 * 两个「待补拉」标记保持为真，使下一次聚焦可以重试。
 */
async function onFormFocusIn(): Promise<void> {
  if ((!optionsCleared.value && !accountsCleared.value) || optionsReloading.value) {
    return
  }

  optionsReloading.value = true
  try {
    // 摘要候选在同一时刻作废（见 `clearOptionCaches` 的调用点），故与那三份字典一并在补拉范围里。
    // 它**自行吞掉异常**（失败只进 `summaryError`），故不影响下面这一句对三份字典成败的判断
    await Promise.all([loadMutableDictionaries(), loadSummaryOptions()])
    optionsCleared.value = false
    accountsCleared.value = false
    cacheNote.value = ''
  } catch (error) {
    const reason = error instanceof ApiError ? error.message : '网络异常'
    cacheNote.value = `（账户、分类与标签列表刷新失败：${reason}，候选可能不是最新）`
  } finally {
    optionsReloading.value = false
  }
}

/**
 * 换币种：先落定新币种，再清空两个账户选择。
 *
 * 上一个币种下选好的账户在新币种里根本不在候选中，留着它提交必然撞上后端的跨币种校验，
 * 不如当场清掉，让用户在新币种的候选里重选。
 *
 * 用 `:value` + `@change` 而非 `v-model` + `@change`：后者两个监听器的执行顺序不确定，
 * 而这里「先更新币种、再按新币种清空」是有序的。
 */
function onCurrencyChange(event: Event): void {
  selectedCurrencyCode.value = (event.target as HTMLSelectElement).value

  primaryAccountId.value = null
  primaryAccountText.value = ''
  counterpartyAccountId.value = null
  counterpartyAccountText.value = ''
}

/**
 * 摘要候选取数失败的说明；为空表示没有失败。
 *
 * **不进 `errorMessage`**：账号已经填好了，摘要候选只是「上次那句话怎么写的」这条捷径，
 * 取不到它照常可以手工输入并提交。挂在摘要字段下方、用弱化的 `.tip` 而不是红色的 `.error`，
 * 说的正是这件事——它是一条「少了个便利」的说明，不是一次失败的记账。
 */
const summaryError = ref('')

/**
 * 拉取摘要候选（本账套 + 本页类型），并**自行吞掉异常**。
 *
 * 与 `loadRecentSameType` 同一处理：它挂在多处取数时机上（进入本页、切换账套、提交后补拉），
 * 其中提交后那一处在 `submit()` 的成功分支里，抛出去会被那里捕获成「记账失败」，
 * 而账其实已经记下了。
 *
 * **类型由 `props.mode` 决定**：收入页只列收入的历史摘要。故**取数前先清掉上一份**
 * （同 `loadRecentSameType` 对该面板的处理），避免页面切换的一帧里渲染出另一种类型的候选
 * ——候选带着「最近使用时间」与次数，看起来与正常数据无从分辨，宁可先空着。
 */
async function loadSummaryOptions(): Promise<void> {
  entriesStore.clearSummaryOptions()
  try {
    await entriesStore.loadSummaries(props.mode)
    summaryError.value = ''
  } catch (error) {
    const reason = error instanceof ApiError ? error.message : '网络异常'
    summaryError.value = `历史摘要加载失败：${reason}，可直接输入`
  }
}

/**
 * 取对手方账户的最近 30 天使用频次（本页记账类型；有分类主键时只看该分类）。
 *
 * 触发时机：进入本页、切换账套、**分类主键变化**、记账成功之后。分类为手工输入的新名字时
 * 没有主键，按「未选分类」取数（不限分类）——那正是此时唯一说得通的统计口径。
 *
 * **失败静默回落默认次序**：排序只是候选排序的一种便利，不影响这笔账能不能记；
 * 在表单里为它挂一条错误提示，会让一次可选数据的失败看起来像记账失败。取不到就保持原序，
 * 用户照常能从完整候选里选到目标账户。
 *
 * 请求带序号（{@link usageRequestSeq}），只有最后一次的结果落地：分类快速切换时，
 * 旧分类的排序不得覆盖新分类的排序。
 */
async function loadCounterpartyUsage(): Promise<void> {
  const sequence = ++usageRequestSeq
  try {
    const usage = await entriesStore.loadCounterpartyUsage(categoryId.value, props.mode)
    if (sequence !== usageRequestSeq) {
      return
    }

    counterpartyUsage.value = new Map(usage.map((item) => [item.accountId, item.usageCount]))
  } catch {
    if (sequence !== usageRequestSeq) {
      return
    }

    counterpartyUsage.value = new Map()
  }
}

/**
 * 取分类的最近 30 天使用频次（本页记账类型；不按分类收窄）。
 *
 * 触发时机：进入本页、切换账套、记账成功之后。分类主键变化**不**触发——统计对象就是分类本身，
 * 选中哪个分类不改变各分类的计数（与对手方频次按分类收窄的口径不同）。
 *
 * **失败静默回落默认次序**：排序只是候选排序的一种便利，不影响这笔账能不能记；
 * 在表单里为它挂一条错误提示，会让一次可选数据的失败看起来像记账失败。取不到就保持原序，
 * 用户照常能从完整候选里选到目标分类。
 *
 * 请求带序号（{@link categoryUsageRequestSeq}），只有最后一次的结果落地：账套切换与提交后的
 * 重取可能并发，旧账套的计数不得覆盖新账套的。
 */
async function loadCategoryUsage(): Promise<void> {
  const sequence = ++categoryUsageRequestSeq
  try {
    const usage = await entriesStore.loadCategoryUsage(props.mode)
    if (sequence !== categoryUsageRequestSeq) {
      return
    }

    categoryUsage.value = new Map(usage.map((item) => [item.categoryId, item.usageCount]))
  } catch {
    if (sequence !== categoryUsageRequestSeq) {
      return
    }

    categoryUsage.value = new Map()
  }
}

/**
 * 「最近 N 次{@link modeLabel}」面板：取数失败的说明；为空表示没有失败。
 *
 * **刻意与 `errorMessage` 分开**：那块面板是表单之外的只读参考，它取不到数不影响「这笔账能不能记」。
 * 混进 `errorMessage` 会让一条失败提示挂在提交按钮下方，读起来像「记账失败了」——账其实没提交过。
 */
const recentError = ref('')

/** 面板的空态文案。空态本身由 `RecentEntryList` 呈现，文案由本页给（首页那句说的是「账目明细」）。 */
const recentEmptyText = computed(() => `当前账套还没有${modeLabel.value}记录。`)

/**
 * 拉取「最近 {@link RECENT_SAME_TYPE_LIMIT} 次同类型交易」。
 *
 * 类型过滤与「一笔一行」的归并都在 store 里完成（见 `stores/entries.ts` 的 `loadRecentSameType`），
 * 本函数只负责把失败转成一句人话，并且**自行吞掉异常**——它挂在下面三处取数时机上，
 * 其中一处在 `submit()` 的成功分支里，抛出去会被那里捕获成「记账失败」，而账其实已经记下了。
 *
 * **取数前先清掉上一份结果**：三种记账类型共用 store 里的同一个槽，页面切换（乃至换账套）时，
 * 上一种类型——甚至上一个用户——的那几行会在新请求回来之前被当成自己的内容渲染出来。
 * 三种类型的金额符号与语义色完全不同，那一帧是实打实的错数据，不是「稍旧的数据」；
 * 宁可先呈现「加载中…」。
 *
 * **三处时机**：进入本页（`onMounted`）、切换账套（`watch`）、**记账成功之后**。
 * 最后那处是这块面板存在的主要理由——记完一笔立刻看到它排在最上面，才知道刚才那笔落对了没有。
 */
async function loadRecentSameType(): Promise<void> {
  entriesStore.clearRecentSameType()
  recentError.value = ''
  try {
    await entriesStore.loadRecentSameType(props.mode)
  } catch (error) {
    const reason = error instanceof ApiError ? error.message : '网络异常'
    recentError.value = `加载最近 ${RECENT_SAME_TYPE_LIMIT} 次${modeLabel.value}失败：${reason}`
  }
}

/**
 * 提交记账。
 *
 * 前端先拦下明显不完整的输入、**不发请求**（后端错误已由 `http.ts` 拼成中文，
 * 但让用户为一处空字段等一次往返没有意义）。
 */
async function submit(): Promise<void> {
  if (!hasAccountSet.value) {
    return
  }

  errorMessage.value = ''
  notice.value = ''

  const currencyCode = selectedCurrencyCode.value
  if (currencyCode.length === 0) {
    errorMessage.value = '请选择币种'
    return
  }

  const accountId = primaryAccountId.value
  if (accountId === null) {
    errorMessage.value = `请选择${primaryLabel.value}`
    return
  }

  const amount = parseAmount(draftAmount.value)
  if (amount === null) {
    errorMessage.value = '请填写有效的金额（须大于 0）'
    return
  }

  const occurredAt = toUtcIso(draftOccurredAt.value)
  if (occurredAt === null) {
    errorMessage.value = '请填写有效的发生时间'
    return
  }

  const summary = draftSummary.value.trim()
  if (summary.length === 0) {
    errorMessage.value = '请填写摘要'
    return
  }

  const remark = draftRemark.value.trim()

  // 分类**可留空**（即「未分类」，后端接受）；填了名字就先在本机拦住超长，
  // 与后端 `Category.Name` 同一列长——让用户立刻看到问题，而不必为一处超长等一次往返
  const categoryNameDraft = categoryText.value.trim()
  if (categoryNameDraft.length > CATEGORY_NAME_MAX_LENGTH) {
    errorMessage.value = `分类名不能超过 ${CATEGORY_NAME_MAX_LENGTH} 位`
    return
  }

  // 标签与分类同理：可留空、可多个、可输入新名字。这里把它切成接口要的两份载荷（已有主键的 + 待按名创建的），
  // 超长同样先在本机拦下——选择框的输入框已带 maxlength，但载荷的合法性不该依赖子组件的一个属性
  const { tagIds, tagNames } = splitTagRefs(selectedTags.value)
  if (tagNames.some((name) => name.length > TAG_NAME_MAX_LENGTH)) {
    errorMessage.value = `标签名不能超过 ${TAG_NAME_MAX_LENGTH} 位`
    return
  }

  // 转账的两个端点都是真实账户，没有「账套之外」这一说，故转入账户必须选定（后端同样会拒）
  if (isTransfer.value && counterpartyAccountId.value === null) {
    errorMessage.value = `请选择${counterpartyLabel.value}`
    return
  }

  // 收支的对手方可留空：留空即「款项来自/去往账套之外」，由后端落到该币种的系统账本账户。
  // 与主账户重合时当场拦下——同一账户自转自的账是两条明细相互抵消的空交易，记了等于没记。
  if (counterpartyAccountId.value !== null && counterpartyAccountId.value === accountId) {
    errorMessage.value = `${counterpartyLabel.value}不能与${primaryLabel.value}是同一个账户`
    return
  }

  // 两者至多传一个：从候选中选定后用户又改了名字，此时子组件已按新文本清空了 id，
  // 故此处按「有 id 传 id、否则传名字」取值即可，不会同时送出两个互相矛盾的字段
  const counterpartyId = counterpartyAccountId.value
  const counterpartyName = counterpartyAccountText.value.trim()

  try {
    const created = await transactionsStore.record({
      type: props.mode,
      accountId,
      amount,
      occurredAt,
      summary,
      remark: remark.length === 0 ? null : remark,
      currencyCode,
      counterpartyAccountId: counterpartyId,
      // 转账恒不传名字（后端拒绝非空取值）：上面已保证此时 id 非空，这一层是防止
      // 将来放宽「转入账户必填」时，这里会悄悄开始按名创建往来账户、绕开账户类型限制
      counterpartyName:
        !isTransfer.value && counterpartyId === null && counterpartyName.length > 0
          ? counterpartyName
          : null,
      // 分类同为「有 id 传 id、否则传名字」；两者皆空即「未分类」，这是合法的，后端不报错。
      // 与对手方不同的是：分类**永远接受按名创建**，转账也不例外——分类没有账户类型那样的限制
      categoryId: categoryId.value,
      categoryName:
        categoryId.value === null && categoryNameDraft.length > 0 ? categoryNameDraft : null,
      // 标签是**多值**，与分类的取值规则刻意不同：这里两份载荷都上报、由后端合并去重
      //（「从候选里选了一个、又手打了一个」是最常见的用法，二选一会让其中一个被悄悄丢掉）
      tagIds,
      tagNames,
    })

    // 记账后清空并可立即接着记下一笔：金额与摘要是逐笔的，沿用上一笔只会导致误提交。
    // 币种与主账户保留（见 `resetFieldsAfterSubmit`）：下一笔多半仍记到同一账户，
    // 而余额会随下面的账户候选原地刷新而更新，保留的不是记账前的旧余额
    resetFieldsAfterSubmit()
    // 分类 / 标签 / 摘要候选作废，等下一次聚焦补拉；账户**不在这里清空**——清空会让保留的
    // 主账户在候选里找不到、「当前余额」行消失。账户改为原地刷新（见 `refreshAccountsAfterSubmit`），
    // 响应回来即显示新余额；后端也可能刚按名新建了往来账户，一并由这次刷新带回
    clearOptionCaches()
    // 后台刷新账户候选：保持主账户的余额行可见并更新为新值。失败不清空成功提示，只进 cacheNote
    void refreshAccountsAfterSubmit()
    // 刚记下的这一笔也改变了对手方的使用频次（分类已复位为「未选」，即不限分类），重取一次。
    // 失败静默回落默认序，不影响下一笔记账
    void loadCounterpartyUsage()
    // 分类频次同理：这一笔用到的分类（含刚被自动创建的）计数变了，候选次序要跟着变
    void loadCategoryUsage()
    // 转账提示读作「转出 A → 转入 B」：两个账户都是用户自己选的，方向和起止点必须一眼看清；
    // 收支则用「主账户（对手方）」的写法，对手方留空时呈现后端落的系统账本账户
    // 分类回显的是**后端落定的那个分类**（本次手工输入的名字可能是刚被自动创建的），
    // 而不是输入框里的文本：只有后端才知道这个名字最终归到了哪一条记录上。
    // 未分类时不显示这一段——空括号不如什么都不要
    const categorySuffix = created.categoryName === null ? '' : ` · 分类：${created.categoryName}`
    // 标签同理回显后端落定的那些（含刚被自动创建的、以及被归到既有同名标签上的），
    // 次序即提交次序；一个标签都没有时整段不显示
    const tagSuffix =
      created.tags.length === 0 ? '' : ` · 标签：${created.tags.map((tag) => tag.name).join('、')}`
    const metaSuffix = `${categorySuffix}${tagSuffix}`

    notice.value = isTransfer.value
      ? `已记录一笔转账：${created.summary} 转出 ${created.accountName} → 转入 ${created.counterpartyName ?? '—'}${metaSuffix}`
      : `已记录一笔${modeLabel.value}：${created.summary} ${created.accountName}` +
        `（${counterpartyLabel.value}：${created.counterpartyName ?? '账本账户'}）${metaSuffix}`

    // 刚记下的这一笔会排在面板最上面（按发生时间倒序）：成功之后再取一次，用户据此核对
    // 它落到了哪个账户、方向对不对。**失败只进 `recentError`**，不推翻上面那条成功提示
    await loadRecentSameType()
  } catch (error) {
    errorMessage.value = error instanceof ApiError ? error.message : '记账失败'
  }
}

// 分类主键变化即重取对手方使用频次：有主键时只数该分类，清空（含输入新名字）时不限分类。
// 只监听主键而非文本——输入过程中每敲一个字都重取一次是白费的，而命中既有同名分类时
// `CategorySearchSelect` 会同步反推出主键，那一刻才是统计口径真正变了
watch(categoryId, () => {
  void loadCounterpartyUsage()
})

// 账套切换后账户候选随之改变：重拉账户并复位表单，避免把账记到上一账套的账户上。
// 未选择账套时清空，避免退出登录后仍残留可见数据（币种字典虽是全局的，也一并清掉）。
watch(
  () => accountSets.currentId,
  async (currentId) => {
    errorMessage.value = ''
    notice.value = ''

    if (currentId === null) {
      accountsStore.clear()
      currenciesStore.clear()
      categoriesStore.clear()
      tagsStore.clear()
      // 面板同理：上一账套的最近几笔不是本账套的事实，留着即为残留数据（与首页面板同一处理）
      entriesStore.clearRecentSameType()
      // 摘要候选同理：上一账套的摘要不是本账套用过的写法
      entriesStore.clearSummaryOptions()
      // 使用频次同理：上一账套的账户计数不是本账套的事实，留着会让候选按别人的使用习惯排序
      counterpartyUsage.value = new Map()
      // 分类频次同理；同时推进序号，使账套切换前发出、尚未返回的请求不得再落地
      categoryUsage.value = new Map()
      categoryUsageRequestSeq += 1
      return
    }

    if (await loadOptions()) {
      resetFields()
    }

    // **不受 `loadOptions` 成败影响**：面板只按「账套 + 类型」取数，与币种/账户/分类/标签字典无关。
    // 把它挂进上面那个 if，字典一失败面板就会留着上一账套的那几行——恰恰是最该清掉的情形
    await loadRecentSameType()
    // 摘要候选同理：本账套名下的摘要与币种/账户/分类/标签字典无关，失败也不该留着上一账套的候选
    await loadSummaryOptions()
    // 使用频次同理：它只按「账套 + 类型（+ 分类）」聚合，与表单候选的加载成败无关
    await loadCounterpartyUsage()
    // 分类频次同理：只按「账套 + 类型」聚合
    await loadCategoryUsage()
  },
)

onMounted(async () => {
  if (!hasAccountSet.value) {
    return
  }

  if (await loadOptions()) {
    resetFields()
  }

  // 同上：与表单候选的加载互不依赖，成功与否都要取自己的那一份
  await loadRecentSameType()
  await loadSummaryOptions()
  await loadCounterpartyUsage()
  await loadCategoryUsage()
})
</script>

<template>
  <section class="record" :data-entry-mode="mode">
    <!-- 未选定账套：交易必然落在某个账套内，此时不渲染表单 -->
    <p v-if="!hasAccountSet" class="hint">
      当前未选择账套，请先点击右上角的【切换】选择账套后再记一笔{{ modeLabel }}。
    </p>

    <template v-else>
      <!-- @focusin：提交成功清空缓存后，在下一次需要候选时补拉（见 onFormFocusIn）。
           用冒泡的事件委派而非给两个选择框加 emit——「何时取数」是表单的事，不是选择框的事 -->
      <form class="form" @submit.prevent="submit" @focusin="onFormFocusIn">
        <div class="field">
          <label class="label" for="record-currency">币种</label>
          <select id="record-currency" :value="selectedCurrencyCode" @change="onCurrencyChange">
            <option v-if="currencyOptions.length === 0" value="">暂无可用币种</option>
            <option v-for="currency in currencyOptions" :key="currency.id" :value="currency.code">
              {{ currency.code }} {{ currency.name }}
            </option>
          </select>
        </div>

        <div class="field">
          <label class="label" for="record-account">{{ primaryLabel }}</label>
          <AccountSearchSelect
            v-model:id="primaryAccountId"
            v-model:text="primaryAccountText"
            input-id="record-account"
            :options="primaryAccountOptions"
            :placeholder="primaryPlaceholder"
            :free-text="false"
          />
        </div>

        <!-- 分类紧跟在主账户之后：它是「这笔账因何而发生」，也是对手方候选排序的收窄条件
             ——选定分类后，来源/目标/转入账户按该分类近 30 天的使用频次排列
             （见 loadCounterpartyUsage）。分类自身的候选则按本页记账类型近 30 天的使用笔数
             倒序（见 loadCategoryUsage）。摘要紧随分类：两者都是这笔账的描述，排在账户与金额之前 -->
        <div class="field field-wide">
          <label class="label" for="record-category">分类（可选）</label>
          <!-- 分类可留空（即「未分类」），也可直接输入一个尚不存在的名字——后端会为它自动创建分类。
               与账户选择框的分工一致：从候选中点选时上报 id，手工输入时上报名字 -->
          <CategorySearchSelect
            v-model:id="categoryId"
            v-model:text="categoryText"
            input-id="record-category"
            :options="categoryOptions"
            :placeholder="categoryPlaceholder"
          />
        </div>

        <div class="field field-wide">
          <label class="label" for="record-summary">摘要</label>
          <!-- 可以从**历史摘要**里选一条填进来，选完仍可继续编辑（见 SummarySearchSelect 的文件头）。
               候选是本账套内**本页这一种类型**用过的摘要，条数与内容都由后端按类型聚合决定 -->
          <SummarySearchSelect
            v-model:text="draftSummary"
            input-id="record-summary"
            :options="summaryOptions"
            :placeholder="meta.summaryPlaceholder"
          />
          <!-- 候选取不到只是一条便利没了，摘要是自由文本、照常可以输入并提交，
               故这条说明不占下面的 errorMessage，也不用醒目的错误色（同 loadSummaryOptions 的说明） -->
          <p v-if="summaryError !== ''" class="tip">{{ summaryError }}</p>
        </div>

        <div class="field">
          <label class="label" for="record-counterparty">{{ counterpartyLabel }}</label>
          <!-- 对手方类型按记账类型收敛（见 counterpartyOptions）：收入/支出只列往来账户，
               转账只列资金/负债账户。转账的转入账户还必须从候选中选定（freeText: false）：
               不存在的名字会被后端创建为往来账户，而转账只允许资金与负债账户。
               候选次序按该账户近 30 天作为对手方的使用频次倒序（见 counterpartyOptions） -->
          <AccountSearchSelect
            v-model:id="counterpartyAccountId"
            v-model:text="counterpartyAccountText"
            input-id="record-counterparty"
            :options="counterpartyOptions"
            :placeholder="counterpartyPlaceholder"
            :free-text="!isTransfer"
          />
        </div>

        <div class="field">
          <label class="label" for="record-amount">金额（{{ selectedCurrencyCode || '—' }}）</label>
          <!-- 刻意用 type="text" 而非 type="number"：后者的 v-model 会隐式转型，
               输入有效数字时是 number、清空时是 string，两种类型混在一个 ref 里 -->
          <input
            id="record-amount"
            v-model="draftAmount"
            type="text"
            inputmode="decimal"
            autocomplete="off"
            placeholder="0.00"
          />
        </div>

        <div class="field">
          <label class="label" for="record-occurred-at">发生时间</label>
          <input id="record-occurred-at" v-model="draftOccurredAt" type="datetime-local" />
        </div>

        <!-- 标签排在摘要之后：两者都是这笔账的描述性文字（「这笔账是什么」），而币种、两个账户、
             金额、发生时间与分类是记账要素。**不要因为「标签与分类同属这笔账的标注」就把它挪回
             分类相邻处**——语义归类与表单排布是两件事；改账弹窗（EntryEditDialog）按同一顺序摆字段，
             两处必须一致 -->
        <div class="field field-wide">
          <label class="label" for="record-tags">标签（可选，可多个）</label>
          <!-- 标签是多值的：候选中点选与手工输入新名字可以**同时**发生，两者都上报、由后端合并。
               已选中的标签以芯片呈现，去掉一个即从数组里删掉——不做「文本 + 主键」那套单值契约，
               理由见 TagMultiSelect 的文件头 -->
          <TagMultiSelect
            v-model:selected="selectedTags"
            input-id="record-tags"
            :options="tagOptions"
            :placeholder="tagPlaceholder"
          />
        </div>

        <div class="field field-wide">
          <label class="label" for="record-remark">备注（可选）</label>
          <input
            id="record-remark"
            v-model="draftRemark"
            type="text"
            maxlength="256"
            autocomplete="off"
          />
        </div>

        <div class="actions">
          <button type="submit" class="submit" :disabled="transactionsStore.loading">
            {{ transactionsStore.loading ? '保存中…' : `记一笔${modeLabel}` }}
          </button>
          <button
            type="button"
            class="ghost"
            :disabled="transactionsStore.loading"
            @click="resetFields"
          >
            重置
          </button>
        </div>
      </form>

      <p v-if="errorMessage" class="error">{{ errorMessage }}</p>
      <!-- 成功提示与「补拉失败」说明共处一条：后者说的是这次记账的附带状况，不是另一件事，
           分成两条提示会让读的人先看到绿色成功、再看到一条同样醒目的失败 -->
      <p v-if="noticeText" class="notice">{{ noticeText }}</p>

      <p v-if="isTransfer" class="hint">
        一笔转账会同时记两条明细——{{ primaryLabel }}与{{ counterpartyLabel }}各一条、
        金额相等方向相反，这正是复式记账的配平方式。两个账户都必须从候选中选定，
        且只允许资金账户与负债账户：往来账户记的是「谁欠谁」而不是「钱放在哪」，
        钱转进转出它并不改变钱的所在。转账也不支持跨币种，只有币种相同的账户之间才能转账。
        发生时间取业务发生时间，可补记往日的转账。
        <strong>分类可以留空</strong>：它是「这笔账因何而发生」，一笔转账只带一个分类；
        填入一个尚不存在的分类名时，会为你在当前账套内自动创建这个分类。
      </p>

      <p v-else class="hint">
        一笔{{ modeLabel }}会同时记两条明细——{{ primaryLabel }}与{{ counterpartyLabel }}各一条、
        金额相等方向相反，这正是复式记账的配平方式。{{ counterpartyLabel }}可以留空，
        留空即表示款项来自或去往本账套之外（记入系统账本账户，该账户不在任何列表与筛选器中呈现）；
        填入一个尚不存在的账户名时，会为你自动创建一个个人往来账户。只有**币种相同**的账户之间才能记账。
        发生时间取业务发生时间，可补记往日的{{ modeLabel }}。
        <strong>分类可以留空</strong>（留空即「未分类」），也可以直接输入一个新名字——
        它会在当前账套内被自动创建；分类不区分收入/支出/转账，同一份字典三类共用。
      </p>

      <!-- 标签这段话与记账类型无关（三种记账的标签口径完全一致），故写在 v-if/v-else 之外、
           只写一遍——塞进上面两段会让同一句话出现两份，改一处漏一处 -->
      <p class="hint">
        <strong>标签可以留空，也可以选多个、输入新名字</strong>：它与分类同属「这笔账的标注」，
        同样不区分收入/支出/转账，区别是<strong>一笔可以标任意多个（不设上限）</strong>——
        从候选里选了几个、又手打了一个新名字，它们会一起挂上去。手打的新名字会在当前账套内
        自动创建为标签；若这个名字已经有了（哪怕是已停用的），会归到它上面，不会另建一个同名的。
        标签在「账目明细」页随交易整体呈现，也可按它筛选。
        <strong>摘要可以从历史摘要里选</strong>：点开摘要框会列出本账套内这一种类型用过的写法
        （最近的在前，附上次使用时间与用过的次数），点一条即填进输入框、且<strong>仍可继续修改</strong>
        ——常用写法不必每次重敲，也能少写出「早餐」「早饭」这类同一件事的两种写法。
        输入关键词即收窄候选，敲一个从没用过的写法照常提交。
      </p>

      <!-- 最近同类型交易：**只读参考**，排在表单下方。放在这里而不是做成弹窗或抽屉，
           是因为用户正是在「再记一笔」的当口拿它比对的（上次这笔记了多少、记到哪个账户、
           用的哪个分类）——要点开才能看的东西，在这个当口不会被打开。
           面板与表单互不牵连：它取不到数不挡着记账，记账失败也不影响它 -->
      <section class="recent-block">
        <div>
          <h2 class="recent-title">最近 {{ RECENT_SAME_TYPE_LIMIT }} 次{{ modeLabel }}</h2>
          <p class="recent-note">
            按发生时间倒序，一笔一行（一笔转账的两个账户各有一条明细，此处只呈现{{ primaryLabel }}
            那一条）；只含资金账户与负债账户上的交易，与「账目明细」页同一口径。
          </p>
        </div>

        <!-- 三态与首页那几块面板同一套写法：失败、加载中、无数据 -->
        <p v-if="recentError !== ''" class="error">{{ recentError }}</p>
        <p v-else-if="entriesStore.recentSameTypeItems === null" class="hint">加载中…</p>

        <!-- 空态与列表都由组件承担。**不传 `show-type`**：整块只有本页这一种类型，
             交易类型标签是冗余的（面板标题已经写明），而首页那块混排三种、必需 -->
        <RecentEntryList
          v-else
          :entries="entriesStore.recentSameTypeItems"
          :empty-text="recentEmptyText"
        />
      </section>
    </template>
  </section>
</template>

<style scoped>
.record {
  display: flex;
  flex-direction: column;
  gap: 1rem;
}

.form {
  display: grid;
  /* 两列自适应：窄屏自动并为一列，无需媒体查询。
     列宽下限是 20rem（320px）而不是原来的 12rem（192px）——**账户选择框的候选行要装得下**：
     姓名 8 个汉字（13px × 8 = 104px）+ 归属范围「个人账户」（12px × 4 = 48px）
     + 7 位数余额「9,999,999.99 CNY」（等宽数字约 106px）+ 两道 0.75rem 间隙（24px）
     + 候选行内边距（17.6px）+ 浮层内边距与边框（8.4px）≈ 308px。
     下限取 320px，留 12px 余量；下限若是 12rem，候选行会把账户名截到只剩 4 个汉字左右。
     **为什么用 min(20rem, 100%) 而不是直接写 20rem**：容器本身窄于 320px 时（如 320px 宽的
     手机，内容区仅约 288px），固定下限会撑破容器、造成整页横向滚动；min() 让下限随容器收敛，
     溢出优先于截断。窄于 320px 时账户名用省略号截断——那是屏幕真的放不下，不是列宽没给够。 */
  grid-template-columns: repeat(auto-fit, minmax(min(20rem, 100%), 1fr));
  gap: 0.85rem;
  padding: 1rem 1.15rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-card);
  background: var(--color-background-soft);
  box-shadow: var(--shadow-card);
}

.field {
  display: flex;
  flex-direction: column;
  gap: 0.35rem;
  min-width: 0;
}

/* 摘要与备注占满整行：文案较长，半行放不下 */
.field-wide {
  grid-column: 1 / -1;
}

.label {
  font-size: 12.5px;
  opacity: 0.75;
}

/* 字段内的一行说明（目前只有摘要候选的取数失败）：全站的「次要小字」只有这一种写法
   （12.5px / 1.7 / 0.7），与 CategorySearchSelect 的「将自动创建」提示同一档。
   **刻意不用 .error 的红框红字**：它说的是「少了一条捷径」，不是一次失败的记账 */
.tip {
  font-size: 12.5px;
  line-height: 1.7;
  opacity: 0.7;
}

.field input,
.field select {
  padding: 0.5rem 0.7rem;
  border: 1px solid var(--color-border-hover);
  border-radius: var(--radius-control);
  background: var(--color-background);
  color: inherit;
  font-size: 13px;
  font-family: inherit;
  box-shadow: var(--shadow-control);
}

.field input:focus,
.field select:focus {
  outline: 2px solid var(--color-accent-soft);
  outline-offset: 1px;
  border-color: var(--color-accent);
}

/* 金额等宽呈现，避免输入时数字左右跳动 */
#record-amount {
  font-variant-numeric: tabular-nums;
}

.actions {
  grid-column: 1 / -1;
  display: flex;
  align-items: center;
  gap: 0.5rem;
}

.error,
.notice,
.hint {
  padding: 0.5rem 0.7rem;
  border-radius: var(--radius-control);
  font-size: 13px;
  line-height: 1.7;
}

.error {
  border: 1px solid var(--color-danger-border);
  background: var(--color-danger-soft);
  color: var(--color-danger);
}

/* 提示色随记账类型走：收/支/转账各有自己的语义色（见 base.css 的类型主题色别名层），
   再复用主色会让「刚记了一笔支出」的确认框与「记了一笔收入」长得一模一样 */
.notice {
  border: 1px solid var(--entry-color, var(--color-accent));
  background: var(--entry-color-soft, var(--color-accent-soft));
  color: var(--entry-color-strong, var(--color-accent-strong));
}

.hint {
  padding: 1rem 1.25rem;
  border: 1px solid var(--color-border-hover);
  border-radius: var(--radius-card);
  font-size: 13px;
  line-height: 1.7;
  opacity: 0.8;
}

/* 「最近 N 次」面板：与上面那张表单同一套描边 + 卡片阴影，两块的边界一眼可辨
   ——上面是「要填的」，下面是「只读的」。**刻意不用 --entry-color**：那个颜色说的是
   「这一页在记什么」，面板里的每一行本就都是这一种类型，再染一遍等于什么都没说 */
.recent-block {
  display: flex;
  flex-direction: column;
  gap: 0.9rem;
  padding: 1rem 1.15rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-card);
  background: var(--color-background-soft);
  box-shadow: var(--shadow-card);
}

/* 面板标题：用 h2 而不是「加大加粗的 p」，读屏用户据此在页内跳转（与首页各面板同一档） */
.recent-title {
  font-size: 14px;
  font-weight: 600;
  color: var(--color-heading);
  opacity: 0.85;
}

/* 面板内的一行说明：全站的「次要小字」只有这一种写法（12.5px / 1.7 / 0.7） */
.recent-note {
  margin-top: 0.25rem;
  font-size: 12.5px;
  line-height: 1.7;
  opacity: 0.7;
}

/*
 * 面板内的状态文案（加载中 / 失败）：卡片自己已经有描边与底色，这两行再各套一层框
 * 会变成「框里套框」，故在此把边框与底色让掉、只保留文字本身（与首页面板同一处理）。
 * 空态那一条由 `RecentEntryList` 呈现，它自带的就是无框文字，不需要在这里再让一次。
 */
.recent-block > .hint,
.recent-block > .error {
  padding: 0.15rem 0;
  border: none;
  border-radius: 0;
  background: none;
}

.ghost,
.submit {
  padding: 0.3rem 0.7rem;
  border-radius: var(--radius-control);
  background: none;
  font-size: 12.5px;
  font-family: inherit;
  cursor: pointer;
  transition:
    background-color 0.3s,
    border-color 0.3s;
}

.ghost {
  border: 1px solid var(--color-accent);
  color: var(--color-accent-strong);
}

/* 实心按钮，但**按记账类型着色**而非品牌主色：绿=收入 / 红=支出 / 蓝=转账。
   颜色经 --entry-color 由 base.css 的类型主题色别名层提供（根元素已标 data-entry-mode），
   故三个页面共用同一个组件、样式里却没有一处 mode 分支；
   文字色仍取 --color-accent-contrast（亮色白字 / 暗色深棕字），三个色值下对比度均已核对。 */
.submit {
  display: inline-flex;
  align-items: center;
  padding: 0.5rem 1rem;
  border: 1px solid var(--entry-color, var(--color-accent));
  background: var(--entry-color, var(--color-accent));
  color: var(--color-accent-contrast);
  font-size: 13px;
  font-weight: 600;
}

@media (hover: hover) {
  .ghost:not(:disabled):hover {
    background-color: var(--color-accent-soft);
  }

  /* hover 用显式的 -strong 令牌而非 filter/color-mix：亮色下要更深、暗色下要更亮，
     同一段 CSS 算不出方向相反的两个结果 */
  .submit:not(:disabled):hover {
    border-color: var(--entry-color-strong, var(--color-accent-strong));
    background: var(--entry-color-strong, var(--color-accent-strong));
  }
}

.ghost:disabled,
.submit:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
</style>
