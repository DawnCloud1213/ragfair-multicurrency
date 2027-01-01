# Ragfair Multi Currency Prices

跳蚤市场「新增报价」窗口的多货币参考价模组：把市场**最低 / 平均 / 最高**价按 **卢布、美元、欧元**三行并排显示在报价输入框左侧，点一下就填进对应货币的报价框。

- 游戏：SPT 4.1.7（Fika 2.4.7 本机验收；兼容 4.1.6）
- 环境：BepInEx 5.4.23.5 + Harmony 2.9.0，net472
- 类型：**纯客户端 UI 模组**，不碰交易事务，Fika 联机无同步影响
- 状态：v0.8.4（v0.8.0–v0.8.3 的悬停高亮、主从待上架卡、在售额度硬闸、报价区收紧、高度自适应、容器选取保持与价格模板守卫已实机验证；v0.8.4 新增待上架卡只读价签、每次 Show 清空旧待上架池、已卖出物品提交防护与 IResult 结果日志——主人 2026-12-26 实机复验无明显问题）

> **下一步计划（尚未实现）**：**实时同币种参考价**（v0.9.0）——报价窗口三行参考价改从同币种在架挂单直接统计。方案与交接见 [docs/实时同币种参考价-方案与交接.md](docs/实时同币种参考价-方案与交接.md)，执行清单见 [docs/实时同币种参考价-待办.md](docs/实时同币种参考价-待办.md)。

## 效果

报价窗口右半边分两块：

**上半部分**：物品模型 + 出售数量（原版的三行参考价自动隐藏）

**下半部分**：参考价与报价输入框并排

```
         最低        平均        最高        报价
      [40 006 ₽]  [48 350 ₽]  [58 009 ₽]   [输入数量 ₽] [₽] ✕
      [   $364 ]  [   $440 ]  [   $527 ]   [输入数量 $] [$] ✕
      [   €308 ]  [   €372 ]  [   €446 ]   [输入数量 €] [€] ✕
```

- 报价输入框缩到行宽右侧 40%
- 三列参考价占左侧 60%，带「最低 / 平均 / 最高 / 报价」表头
- **点击任意价格**：先清空另外两种货币的报价，再把该数值填入对应货币的输入框
- **悬停任意价格数字**：套用原版「提交报价单」按钮的自带高亮（同一套 `DefaultUIButtonAnimation`：白底淡入、文字转黑），移出自动恢复
- **选了 2 种以上不同种类**：在「费用」下方出现只读「待上架」区，同 `Item.Compare` 的同类物品合成一格（缩略图 + 名称 + ×数量）；点中某格，上方「报价」整块切换为该类的物品预览、参考价与三行货币输入，各类币种和单价分别记住；点「提交报价单」按类拆成多张独立报价单（一张单仍只含一种物品、一种货币）
- **在售额度整批硬闸**：顶部实时显示 `在售 x / 上限 y · 还能上 z 类`；选中类别数超过 `MaxOffersCount - MyOffersCount` 时，一张都不发（按钮置灰，提示要取消几类）

## 安装

1. 把 `dist\BepInEx\plugins\RagfairMultiCurrency\RagfairMultiCurrency.dll` 复制到
   `<游戏目录>\BepInEx\plugins\RagfairMultiCurrency\`
2. 重启游戏

> 游戏运行时也能部署：`build.ps1` 检测到 dll 被占用会自动改名归档再放新文件，重启游戏后生效。

## 构建

需要 Windows 自带的 .NET Framework `csc.exe`，并指定 SPT 客户端目录：

```powershell
$env:SPT_GAME_DIR = "X:\your\SPT\client\folder"
powershell -ExecutionPolicy Bypass -File build.ps1 -Deploy
```

## 发布

发布走本地脚本，**刻意不接 CI**：编译要 SPT 客户端里的 `Assembly-CSharp.dll` / `BepInEx.dll` 等第三方程序集，它们不能入库，云端也拿不到。

```powershell
$env:SPT_GAME_DIR = "X:\your\SPT\client\folder"
powershell -ExecutionPolicy Bypass -File tools\PublishRelease.ps1 -Version 0.4.6
```

脚本依次做：校验工作区干净且 HEAD 已推送 → 编译 → 打 annotated tag `v0.4.6` → 推 tag → `gh release create` 建发布页并挂上 dll → 下载回来自校验 SHA256。

- 想先看它要做什么：加 `-DryRun`（不编译、不打 tag、不上传）
- 已有构建产物不想重编：加 `-SkipBuild`
- 说明页模板在 `tools\release-notes-template.md`，变更列表自动从上一个 tag 到 HEAD 的提交生成；想手写就传 `-NotesFile`

## 配置（游戏内按 F12）

| 配置 | 默认 | 说明 |
|---|---|---|
| `General.Enabled` | true | 总开关 |
| `General.Scope` | AddOfferWindowOnly | 只在新增报价窗口生效 / All 全部市场价面板 |
| `General.InstantAutoSelectSimilar` | true | 「自动选择同类物品」勾选后立即生效（原版要重开窗口）；取消勾选时收缩到最后点击的那件 |
| `General.MultiKindAutoSelect` | true | 可同时勾选多个不同种类；点「自动选择同类物品」后每个已勾种类都各自展开成同类；关掉恢复 v0.5.0 的单锚点行为 |
| `Rates.RoublesPerUsd` | 110 | 1 美元 = 多少卢布 |
| `Rates.RoublesPerEur` | 130 | 1 欧元 = 多少卢布 |
| `Display.ShowUsd` | true | 显示美元行 |
| `Display.ShowEur` | true | 显示欧元行 |
| `Display.Decimals` | 0 | 换算后保留几位小数 |
| `Display.Colorize` | true | 给数值上色 |
| `Display.UsdColor` | #4CD964 | 美元颜色 |
| `Display.EurColor` | #5B8DEF | 欧元颜色 |
| `Display.HideVanillaPrices` | true | 隐藏原版参考价与「要求」标题 |
| `Display.PriceHoverHighlight` | true | 悬停可点价格数字时复用原版按钮高亮；关掉回到普通价格文字 |
| `General.GroupedQuotes` | true | 选 2 类以上时在「费用」下方显示待上架只读卡（主从视图）并允许分组拆单；关掉回落原版混类拦截 |
| `Layout.FontSize` | 14 | 参考价字号（14 = 与原版一致） |
| `Layout.LineSpacing` | 1.0 | 行距倍率 |
| `Layout.CompactQuoteArea` | true | 收紧报价区各块之间的垂直空隙（只改 LayoutGroup 的 spacing/上下 padding，不缩放控件）；F12 关掉会还原原间距 |
| `Layout.CompactQuoteGap` | 8 | 开启 CompactQuoteArea 时的区块间距（原版为 20）；改后需重开报价窗口 |
| `Debug.DumpLayout` | false | 重新 dump 面板层级（改布局时才开） |
| `Debug.LogPrices` | true | 每次取价写日志 |
| `Debug.DryRunGroupedSubmit` | false | 只测试用：true 时分组提交只写「DRY-RUN」日志、**不发任何报价单**；正常玩请保持 false |

`Layout.*` 支持游戏内 F12 实时调整，改完切一下物品重新取价即生效，不用重启。

## 工作原理

```
AddOfferWindow.SetPrices()
  → ItemMarketPricesPanel.UpdatePrices(templateId)
  → RagFair.GetMarketPrices(templateId, CG_UpdatePrices)      异步
  → CG_UpdatePrices(ItemMarketPrices result)                  ← 模组 Postfix 挂这里
  → 原版把 result.min/avg/max（卢布）写进三个 label
  → 模组按汇率换算，写进自己建的三行价格格
```

### 点击填价（IL 反编译实测）

```
AddOfferWindow.PricesPanelOnOnPriceClick(float p)
    → _rubRequirementView.SetValue(p.ToString("F0"))

RequirementView.SetValue(string s)
    → AtInput(s)
        → 去掉空格/逗号 → int.TryParse → Mathf.Clamp(0, 100000000)
        → _inputField.text = 格式化后的数字
        → _onQuantityChange.Invoke()      ← 报价重算
```

所以模组只需要「按货币找到 `RequirementView`（`_currency` 字段）→ 调 `SetValue`」；
清空其它货币同样是 `SetValue("")` → `AtInput` 判空 → `ResetRequirementInformation()`。

### 价格数字悬停高亮（v0.7.0）

- 复用的是原版提交按钮身上的 `DefaultUIButtonAnimation`：`PlaceOfferButton` 的 Background Image 克隆一份，连同 `_normalImageColor` / `_highlightedImageColor` / 淡入淡出参数、`_normalLabelColor` / `_highlightedLabelColor`（黑字）等一起配到每个 `RMC_Price_*` 格；再挂原版 `TweenAnimatedButton`，Enter / Exit 由它调 `TransitionToState(Normal/Highlighted)`。
- 价格数字的颜色改成直接写 `TextMeshProUGUI.color`（不再用 `<color=#...>` 富文本）——TMP 富文本的颜色会压过 Label.color，悬停动画要设的黑字就会被白底吃掉。悬停中若刚好重新取价，只更新「移出后要恢复的 normal 颜色」，不覆盖动画当前黑字。
- 开关：`Display.PriceHoverHighlight`（默认 true，F12 可改；关掉时卸下高亮组件并恢复普通文字色）。
- 验证：实机上光标停在 HL 上，整格变原生白底、黑色「18,741 ₽」清晰可见；移开恢复，点击填价逻辑不变。

### 「待上架」主从视图 + 一键拆单 + 在售额度硬闸（v0.8.0）

选中 2 种以上不同种类（`Item.Compare` 判定）后，在「费用」下方、「提交报价单」上方插入 `RMC_PendingGroupsPanel`：

```
在售 0/7 · 还能上 7 类 · 待上架 4 类/4 件 · 还差 4 类未填单价
┌ [图] KAC RIS ×1 ┐ ┌ [图] SCAR准星 ×1 ┐ ┌ [图] AXMC短 ×1 ┐   ← 只读小卡，每类一格
└ [图] …（第 4 类在块内滚动） …
```

- **红框 = 待上架清单**：每类按 `Item.Compare` 合并一格（同型号同组装才算同类），数量 = 该组 `StackObjectsCount` 之和 `×N`；格上只有缩略图（复用原版 ItemView 的 sprite）、名称、数量。3 列排，58 高卡片；v0.8.2 起面板高度实时量到「提交报价单」上方（留一个父级 VLG spacing），能显几行就显几行，更多类在块内用滚轮滚，不顶走提交按钮。
- **绿框 = 当前选中类别的原版报价区**：点任意一格 → `_active` 切到该类，原版「报价」整块（物品预览/名称、最低/平均/最高参考价、三行 `₽/$/€` RequirementView）跟着换成该类的信息。当前格金边/金色底高亮；每类的 `Currency`、`Price` 独立保存，切走再切回不丢；同一时刻只编辑一格。
- **实现要点（踩过的坑）**：原版 `ItemSelectionChanged(item,true)` 的前半段拿参数 `item` 比较刷新预览，但结尾把 `_selectedItem` 赋成 `_offerContext.SelectedItem`（不是参数）。切类时必须先 `context.SelectedItem = 该类代表物品` 并把 `_selectedItem` 置空强制它走刷新分支，再 `SetPrices()`；否则同模板时原版会跳过标签刷新，出现「金卡 KAC RIS、绿框还是 AXMC」的错配。另 `_selectedCountLabel` 会被原版按全选件数更新，本模组每帧把它改回当前类 ×数量。
- **在售额度（v0.8.0 新查清）**：`MaxOffersCount = GetMaxOffersCount(MyRating)`，按 rating 区间 + 特殊版 `countForSpecialEditions` 选；本机当前 `rating=55.32`（Unheard，30~60 档）是 **7**（普通版同档 6；评级变档会变 8、9…，**不能写死 7**）。`MyOffersCount = _myOffers.Count` 数的是**报价单张数**，不是件数；一类一单 = 占 1 个额度。
- **原版只在入口拦**：`RagfairScreen.UpdateAddOfferButton` 在 `MyOffersCount >= MaxOffersCount` 时禁用「＋新报价单」并挂 `Reached maximum amount of offers` tooltip；`AddOfferWindow.AddOffer` 自身不查，SPT 4.1.7 的 `RagfairController.AddPlayerOffer` 也只验物品/requirements（`MaxActiveOfferCount` 只有数据模型引用）。**所以批量拆单不能指望原版兜底，必须模组自己守。**
- **整批硬闸（已实机验证）**：`remaining = max(0, MaxOffersCount - MyOffersCount)`；组数 ≤ remaining 才可提交；组数 > remaining → **一张都不发**，顶部提示如 `在售 0/7 · 还能上 7 类 · 已选 8 类，超出 1 类：请取消 1 类或等空位`，`_addOfferButton.Interactable=false`；`AddOfferPrefix` 里还会再算一次（即使绕过按钮、直接调用 AddOffer 也不发）。额度每帧刷新，旧单卖掉/到期后会实时变。
- **拆单**：沿用 v0.7 的路径——每组先 `CheckRestrictions`，再一个 `BarterTemplate{_tpl=所选货币模板, count=单价, onlyFunctional=false}`，调用原版 `RagFair.AddOffer(false, 该组物品 Id[], requirement[], callback)`，回调走 0/2/1 的 `ItemAddress.RaiseRemoveEvent`。原版一张单 = 一种物品 + 一种货币 + 一个单价，因此一组一张独立报价单。
- 混类批量固定 `sellInOnePiece=false`（每件单价），原版「作为整体交易」开关只在单类原版路径生效；批量提交不弹原版低价/高价二次确认，填多少就按多少提，请自己核对。干跑/真提交共用相同校验与 payload，只有 `Debug.DryRunGroupedSubmit=true` 时只写日志、直接 return，不调 `RagFair.AddOffer`。
- **v0.8.0 干跑验收（2026-12-25，SPT 4.1.7）**：4 类分别填 USD 111 / USD 37 / EUR 222 / RUB 333 → `submitInteractable=True`、4 条 `DRY-RUN grouped offer`；加选到 8 类 → 出现上面的超出 1 类提示、`submitInteractable=False`，硬调 AddOffer 被 `blocked by active offer quota` 拦下且无新增 DRY-RUN；`RagfairAddOffer` 日志 0 次、`MyOffersCount` 始终 0，**没有真实发单**。
- 回退：`General.GroupedQuotes=false` 即不显示待上架区、不接管提交，回到原版混类被 `IsAllSelectedItemSame` 拒绝的情况；`Debug.DryRunGroupedSubmit=true` 只用于测试。

### 报价区垂直空隙收紧（v0.8.1）

v0.8.0 的待上架卡把「费用」下方塞满了，红框里的报价区仍保留原版的大空隙。v0.8.1 在 `AddOfferWindow` 上只收紧 `VerticalLayoutGroup` 的 spacing 与上下 padding——**不改 RectTransform 的 scale、控件 preferred size、字号或文字内容**，更不会把预览或整块画面压扁。

| 位置 | 原值 | v0.8.1 |
|---|---:|---:|
| `RequirementPart` 块间 spacing | 20 | 8（`Layout.CompactQuoteGap`） |
| `RequirementPart` padding 下边 | 23 | 2（上边 0 不变） |
| `ItemName`（Labels 内）VG spacing | 5 | 2 |
| `RequirementsPanel` spacing / 下 padding | 4 / 8 | 2 / 2 |
| `ExpirationPanel` spacing / 上下 padding | 5 / 8 | 2 / 2 |
| `ResultPanel` spacing | 20 | 2 |
| `PlaceOfferButton` 上下 padding | 8 | 2 |

- 注入点是 `GroupedQuotesPatch.UpdatePostfix` 里每帧调用 `TryCompactQuoteArea`（每个窗口实例只做一次）；`CompactQuoteArea=false` 或 `General.Enabled=false` 时 `TryRestoreQuoteArea` 把原值还回去并立刻 `ForceRebuildLayoutImmediate`。
- **v0.8.1 实机验证（2026-12-25，SPT 4.1.7）**：开窗时日志 `compact root: spacing 20 -> 8; padding top/bottom 0/23 -> 0/2`，随后 `ItemSelectionChanged` 依次到 `pending panel rebuilt: groups=2/3/4`；4 组时（KAC RIS、SIG可折叠准星、M10 .338LM、AXMC短）第一行 3 张卡 + 第 4 张在第二行露头，状态行/提交按钮/价格表都在，字号和文字没被裁、没有重叠。全程只选物和填价验证布局，**没有提交任何报价单**。
- `CompactQuoteGap` 可在 F12 改（0~20，原版 20）；改后重开报价窗口生效。关掉 `CompactQuoteArea` 会还原原间距（F12 立即生效、无需重启）。

### 待上架区撑满空档 + 同类多件去重（v0.8.2）

- **重复卡根因**：`BuildGroups` 里 `next.Add(found)` 无条件执行——3 个同类弹夹时，第 2、3 件都在 `next` 里找到同一个 `GroupEntry` 又 `Add` 了一次，`_groups` 便成了 `[同一个, 同一个, 同一个]`。于是 3 张卡各 `×3`，提交时同一组 3 件物品还会被发 3 次 `RagFair.AddOffer`（真实提交日志 4 条 sending 里后 3 条 kind 相同）。改为 `if (!next.Contains(found)) next.Add(found);`：每类只留一个引用，`Quantity` 仍 = 该类所有 stack 之和。
- **高度自适应**：`RebuildPanel` 做完后调 `FitPanelToButton`：先 `ForceRebuildLayoutImmediate(RequirementPart)`，只取 `RMC_PendingGroupsPanel` 和 `PlaceOfferPanel` 自己的四角（`GetWorldCorners` → `reqRect.InverseTransformPoint`，**不要用会合并滚动内容的 bounds 包围盒**），算 `高度 = 现高 + (按钮顶 − 面板底) − 父 VLG.spacing`，写回 `LayoutElement.preferredHeight/minHeight` 并把 viewport 的 height 一并调好。上限是 `PlaceOfferPanel` 的顶（它 `ignoreLayout=true`，VLG 不会替它留位）；不碰 scale、字号、卡片高。
- `UpdateStatus` 每帧走 `RefreshPanelHeight`，只在测得高度和现高相差 ≥0.75 时重排一次；F12 开关 `CompactQuoteArea` 改变 spacing 后会自动缩回不重叠。日志：`pending panel fitted: height 104 -> …; buttonTop-rootBottom=… gap=… rows=…` 与 `pending panel refitted: …`。
- **成功回调的 null 防护**：`CompleteGroupedOffer` 原本沿用原版 `item.CurrentAddress.Equals(address)`，成功移除后 `CurrentAddress` 可能是 null → `NullReferenceException`（2026-12-26 真实提交日志里四次）。改为 `now != null && now.Equals(address) ? CommandStatus.Failed : CommandStatus.Succeed`（`CommandStatus.Succeed=1 / Failed=2`），并写一条 `grouped offer callback: item=… status=… currentAddress=…` 日志。
- **v0.8.2 验收（待主人实机复验）**：部署并重启后，选 3 个同类弹夹 + 另一种类应只出现一张该弹夹 `×3` 卡；待上架面板应撑到「提交报价单」高亮按钮上方、保留下方间隙、不覆盖按钮。

### 待上架价签 + 关窗清旧池（v0.8.4）

- **只读价签**：每张待上架卡在标题右上挂一个 `TextMeshProUGUI`（`GroupEntry.PriceTag`，`RefreshPriceTags()` 在 `UpdateStatus` 和重建面板时刷新）。未填价显示橙色「未标价」，已填价显示绿色「已标价 1,234 ₽」（USD `$`、EUR `€`，取该卡独立记住的币种 + 单价）；不改卡片字号/布局，也不抢点击。
- **旧待上架池根因**：原 `ShowPrefix` 把「带 itemToSelect 的 Show」都当容器重入 carry——从仓库右键新增报价同样带 itemToSelect，把上次关窗的 7 类整池带回；已卖掉的物品没有 parent，提交便抛 `Trying to get parent of an item that doesn't have a parent` 并「有音效却没提交」。v0.8.4 改为**每次 Show 都是全新报价会话**：`ShowPrefix` 重置 carry，`ShowPostfix` 清 `_groups/_active` 并重建面板，`ClosePrefix` 一并清空；日志 `show fresh: … previous pending groups discarded`。
- **失效物品防护**：`SubmitGrouped` 开始先扫 `SelectedItems`，`CurrentAddress == null` 的物品 `DeselectItem` 后提示「有 N 件已卖出/移动的物品，已从选择中移除…」并中止本次提交；payload 构建的 `item.Parent` 包了 try/catch，不再炸。另补 `RagFair/CG_AddOffer.method_0(IResult)` 前缀日志 `ragfair addOffer result: succeed=… error=…`——原先用无参回调判定成功并不可靠。
- **验收（2026-12-26，SPT 4.1.7）**：关窗后同坐标再右键新增报价，旧 2 类待上架池不再回来；价签从橙「未标价」变绿「已标价 726 ₽」→ 换卡后各自显示；提交得到 `succeed=True error=<null>`、无 `grouped submit failed`；主人随后实机复验无明显问题。

### ### 「自动选择同类物品」为什么勾了不生效（v0.5.0 修）

原版的勾选回调是空壳：

```
AddOfferWindow.AutoSelectSimilarChanged(bool v)
    → _offerContext.AutoSelectSimilar = v      # 只存了个布尔值，什么也没做
      ret

RagfairNewOfferContext.set_AutoSelectSimilar(bool v)
    → _autoSelectSimilar = v                   # 存值
      ret
```

真正干活的是 `RagfairNewOfferContext.SelectItem(Item)`，它在内部读这个开关：

```
if (AutoSelectSimilar) {
    list = 同容器同类.Where(Item.Compare).Where(CanBeSelectedAtRagfair).OrderBy(...)
    ClearSelectedList()
    for (i = 0; i < Min(list.Count, 容量上限); i++) AddToSelection(list[i])
}
```

而这个方法的调用方全游戏只有三处：点物品(`RagfairNewOfferItemView.OnClick`)、
打开窗口时传入选定物品(`AddOfferWindow.Show`)、`TrySelectFirstAvailableItem`。
**勾选回调不在其中**，所以勾选时没有任何东西被重新选中，必须重开窗口才会走 `SelectItem`。

v0.5.0 的补丁：

| 补丁 | 作用 |
|---|---|
| `AddOfferWindow.AutoSelectSimilarChanged` Postfix | 勾选 → `ClearSelectedList()` + `SelectItem(锚点)`；取消 → 逐项 `DeselectItem` 只留锚点 |
| `RagfairNewOfferContext.SelectItem` Postfix | 记住最后点击的物品，作为取消勾选时的收缩目标 |

**关键坑**：`SelectItem` 开头是
`if (_selectedItems.Contains(item)) { DeselectItem(item); return; }`，
勾选那一刻锚点已经在选中集合里，直接调用会变成"全部取消选择"，
所以必须先 `ClearSelectedList()` 再 `SelectItem`。

### 多种类多选 + 批量同类展开（v0.6.0）

v0.5.0 只记一个 `_lastAnchor`，而且原版 `SelectItem` 的非自动分支里
`if (SelectedItem != null && !SelectedItem.Compare(item)) ClearSelectedList();`
会让不同种类互相顶掉——「勾选多个种类」本来就叠不起来。

v0.6.0 改为按种类保存「种子」：

1. 自动开关关闭时：点另一种类不再清空前面勾的，选择累加（点已选中的仍是取消该件）。
2. 点「自动选择同类物品」：把当前选中物品按 `Item.Compare` 分成各类，
   对每一类沿用原版筛选（同容器、`Item.Compare`、`RagFair.CanBeSelectedAtRagfair`）
   展开同类；排序同样是「已选中 → 锚点 → 其它」；
   容量仍按 `MaxAvailableCellsSize`（本机配置 300 格）由所有种类共用总格数来卡。
3. 开着时再点新种类：把这一类同类并入已有选择，不再清空前几类。
4. 取消勾选：只留手点的那几件（每个种类都在），不再只留最后点击的一件。
5. 重开窗口（`_offerContext` 换成新实例）自动清空所有状态。

| 补丁 | 作用 |
|---|---|
| `RagfairNewOfferContext.SelectItem` Prefix | v0.6.0 多选逻辑；`CanBeSelectedAtRagfair` 拒收时返回 true 让原版出原提示 |
| `RagfairNewOfferContext.SelectItem` Postfix | 仅旧的单锚点路径使用（`MultiKindAutoSelect` 关掉时） |
| `AddOfferWindow.AutoSelectSimilarChanged` Postfix | 开 → 按种子清单展开全部类；关 → 恢复手点种子 |

配置 `General.MultiKindAutoSelect` 默认 true，关掉回落 v0.5.0 行为。
**原版仍限制**：`AddOfferWindow.AddOffer` 开头用 `IsAllSelectedItemSame`
（所有选中项都要 `Compare` 同一类）拦下「不同物品」提交；本版不改这条校验。

### 布局挂载点（实机 dump 得到）

```
AddOfferWindow        rect=1920x1080  全屏拉伸容器（不能用来定位）
  Inner               rect=1200x970   真正的对话框，居中
    Contents          rect=1200x951   HorizontalLayoutGroup
      Right Part      rect=524x951    VerticalLayoutGroup
        RequirementPart  要求区块，VerticalLayoutGroup
          PreviewPanel   物品预览区（上半部分）
          Requirement (RUB/USD/EUR)   报价行
            Quantity   行容器，InputField + Currency 图标
```

- 价格格挂在每行 `Quantity` 容器下，锚定在左侧 `0% / 20% / 40%` 三列
- 原版 `InputField` 的 `anchorMin.x` 从 0 改为 0.6，输入框缩到右侧 40%
- 表头挂在卢布行 `Quantity` 的上方（`offset 18~38px`）

### 隐藏原版文本的方式

不靠文字内容猜，按 `EFT.UI.LocalizedText.localizationKey` 精确匹配：

| key | 中文文本 |
|---|---|
| `ragfair/REQUIREMENTS` | 要求 |
| `ragfair/(per one item)` | (每一件物品) |
| `ragfair/(per all items)` | (全部物品) |

这样在任何语言环境下都不会误伤无关文本。

### 关键 API（反射 `Assembly-CSharp.dll` 实测）

| 类型 | 成员 | 说明 |
|---|---|---|
| `EFT.UI.Ragfair.ItemMarketPricesPanel` | `_lowestLabel` / `_averageLabel` / `_maximumLabel` / `_pricesPanel`（public） | 原版价格面板 |
| `EFT.UI.Ragfair.ItemMarketPrices` | `min` / `avg` / `max`（public float，卢布） | 价格数据 |
| `EFT.UI.ClickableUIText` | `_textMessage`（public `TMPro.TextMeshProUGUI`）、`SetText(...)` | 可点击文本控件 |
| `EFT.UI.Ragfair.RequirementView` | `_inputField` / `_currency` / `SetValue(string)` / `AtInput(string)` | 报价输入框 |
| `EFT.UI.LocalizedText` | `localizationKey`（public） | 本地化 key |
| `EFT.InventoryLogic.CurrencyUtil` | `GetCurrencyChar(ECurrencyType)` | ₽ / $ / € 符号 |

## 日志

`<游戏目录>\BepInEx\LogOutput.log`，搜 `[RMC]`：

- `hook fired; ... rawRoubles min/avg/max = ...` — 每次取价与换算
- `row cells created for RUB/USD/EUR` — 价格格创建
- `requirement text: "..."  key="..."  hide=...` — 原版文本的隐藏判定依据
- `cleared other currencies, filled USD with 342` — 点击填价结果
- `auto select applied; item="..." selected=N` — 勾选后立即选中了 N 件
- `auto select released; kept="..." removed=N` — 取消勾选后保留锚点、移除 N 件
- `auto select applied (multi-kind); kinds=N seeds=N before=N selected=N` — 多种类展开结果
- `auto select released (multi-kind); seeds=N kinds=N removed=N selected=N` — 取消勾选后恢复手点种子

## 版本历史

| 版本 | 内容 |
|---|---|
| v0.1.0 | 把换算值追加到原版每行末尾 —— 文本超宽自动换行，挤成一坨，废弃 |
| v0.2.0 | 改成独立 6 行块，但挂到了全屏的 `AddOfferWindow` 根节点，跑到屏幕左下角 |
| v0.2.1 | 改挂 `Labels`（价格面板父级），锚定右上，实机验收通过 |
| v0.3.0 | 6 行改成可点击控件，点击按货币填入对应报价框 |
| v0.4.0 | 改成要求区的 3×3 九宫格（布局占用空间，体验一般） |
| v0.4.1 | 改为「输入框缩短 + 左侧三列价格」，上半原版参考价隐藏 |
| v0.4.2 | 加表头（最低/平均/最高/报价） |
| v0.4.3 ~ v0.4.4 | 隐藏「要求」「(每一件物品)」标题 |
| v0.4.5 | 改为按 localizationKey 精确隐藏，杜绝误伤；点击填价时清空其它货币 |
| v0.5.0 | 「自动选择同类物品」勾选即生效，无需重开窗口；取消勾选收缩到最后点击的物品 |
| v0.6.0 | 可同时勾选多个不同种类；点「自动选择同类物品」后逐个种类展开同类，取消勾选恢复手点种子 |
| v0.7.0 | 价格数字套用原版按钮悬停高亮；多类选中显示「待上架」分组侧栏，逐类选货币/单价，一次点击按类拆成独立报价单（干跑验证） |
| v0.8.0 | 待上架改为「费用」下方红框小卡（同类型一格）+ 点卡切换上方绿框报价区；加整批在售额度硬闸（数报价单，不写死 7；超额一张不发）；只读卡每类一段独立币种/单价记忆（干跑与额度验证） |
| v0.8.1 | 报价区垂直空隙收紧：根 spacing 20→8、下 padding 23→2，嵌套 VLG spacing/padding 同步收紧（只改间距，不缩放控件）；新增 `Layout.CompactQuoteArea` / `CompactQuoteGap`，关掉还原原值；4 组待上架实机验证 |
| v0.8.2 | 同类多件重复卡修复（`_groups` 每类只留一个引用，数量仍为全部 stack 之和）；待上架面板按实测几何自动撑到「提交报价单」上方（不碰 scale/字号/卡片高）；提交成功回调 CurrentAddress 为 null 时的空引用防护 |
| v0.8.3 | 修复容器打开清空待上架区：原先误把 `ShowPostfix` 挂在继承的无参 `Window<TContext>.Show()`，打开容器重入时把状态清掉；改为 patch `AddOfferWindow` 声明的 7 参 Show，并仅在全新报价单时清空。修正待上架面板高度公式方向（4 类时可显 2 行）。另修复容器内物品视图被 Kill（关闭容器）时 DeselectItem 误取消刚选的物品，容器内选取不再丢失。价格模板守卫：UpdatePrices 记每个面板最新 templateId，GetMarketPrices 回调包装后丢弃旧模板晚到响应（修复标题/参考价错配） |
| v0.8.4 | 待上架卡新增只读价签（橙色「未标价」/绿色「已标价 N ₽、$、€」）；每次 Show 都是全新会话——关窗/重开彻底清掉旧待上架池（修掉 carry 语义与已卖物品仍留在池中）；提交前清除 `CurrentAddress == null` 的失效物品并中止、`item.Parent` 异常兜底；补 `RagFair/CG_AddOffer.method_0(IResult)` 成功/错误日志 |

## 已知限制

- 汇率是配置项（默认 110 / 130），不自动读取游戏内交易者换汇报价
- 只在客户端显示，队友视角看不到