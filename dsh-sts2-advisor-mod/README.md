# dsh-sts2-advisor-mod

给《杀戮尖塔 2》（支持 v0.113.0 / v0.114.0，loader 按游戏版本自动挑变体）用的桥接 mod，配合 `../dsh-sts2-advisor/` 这个 DSH 插件。

分工：SpireStrategist 在本地把「候选 + 评分 + 推荐 key」算好，原子写到 `latest-decision.json`；本 mod 读那份结论喂给 DSH 的廿（`adv_next`）；廿看一眼做取舍，用一个 index 回传（`adv_choose`），本 mod 转成游戏自己的 `sts2_choose` 动作打回去。廿不读原始盘面、不逐张推理、不出牌。战斗交给 XiaoSpireHint 或 CombatSolver（二选一）自动打。

本目录是**游玩版**：`adv_next` 默认不返回 `recommended` 箭头，廿先自己选；`adv_choose` 回执里才给事后对账。想要「跟着推荐走」的参观版，见 `../dsh-sts2-advisor-mod-visit/`。

## 来源与改动

**本目录是 YuWan886/STS2-AiTeammate（MIT）的完整副本**——整个项目原样搬来，不是只取桥接层。原项目版权归 YuWan_SAMA 及贡献者所有，保留其 MIT 授权（见 `LICENSE`）。我们**没有重写底座**，只在这个副本上做了本地改动，一共 8 个文件（7 改 1 增）：

- `AiTeammateCode/Agent/AgentAdvisorTools.cs`（新增）：adv_* 四个 call 的实现，四种结论的取数与对账。
- `AiTeammateCode/Agent/AgentToolExecutor.cs`（改）：`ExecuteAsync` switch 加 `adv_ping`/`adv_next`/`adv_note`/`adv_choose`，无决策机械步骤折进 `adv_next`，落回后自动扫 proceed。
- `AiTeammateCode/Agent/AgentActions.cs`（改）：skip 真关屏、商店开/关货架、假商人购买等动作分派。
- `AiTeammateCode/Agent/AgentSnapshot.cs`（改）：假商人货架识别、每界面退出动作。
- `AiTeammateCode/Patches/RoomPatches.cs`（改）：修战斗求解器丢牌冲突（见下）。
- `AiTeammateCode/Settings/AiSettings.cs`、`AiSettingsPage.cs`（改）：游玩版两个开关 `SuppressRecommended`/`HideScores`。
- `README.md`（改）：本文档。

其余代码、patch、资源、本地化、构建脚本基本沿用上游，只额外改了 `RoomPatches.cs` 的 `FromHandAiPatch`：战斗中（`CombatManager.Instance.IsInProgress`）直接放行手牌选择给原版 UI，不再 park 成 `hand_select` 决策——否则会抢战斗求解器丢牌要用的 `FromHand` 通路、把它变成没人应答的挂起决策，求解器就卡住反复重试。战斗外的删牌/升卡/变牌走 `FromDeck*`，仍照常 park 给 agent。上游其余常驻 Harmony patch 原样保留。

我们新增的取数**不加 Harmony patch**，靠反射读游戏里已经加载的推荐数据，所以重启时机无所谓。四种决策的取数路径：

- 事件 / 抓牌 / 营火：读 SpireStrategist 落盘的 `latest-decision.json`。
- 地图路线：它不落盘，反射调它自己的 `RouteAdapter.Preview` 现算，按 `(col,row)` 对齐游戏地图节点 index。
- 升卡 / 移除选牌：它只写进 session 的 `selection_advice` jsonl，读最近记录、按卡名对齐到游戏牌位 index（直接按序号会升错卡）。
- 卡牌评分：反射读 CardProbMod 的 `CardDatabase.Data`，作为 draft 选项的补充信息附在 note 里；主推荐仍是 SpireStrategist（它懂流派，CardProbMod 只是全角色通用胜率表）。
- 商店：反射读 SpireStrategist 的 `shop_preview` 事件（session jsonl），按 卡名+类型 对到货架格位。塔二删牌收益降，note 里会标出删基础牌的偏好。每个条目带**稳定 `entry_id`**（`MerchantEntry.Id`，购买不会重新编号）和 **`detail` 效果说明**（遗物/药水 `DynamicDescription`、卡牌卡面全文）；`index` 在每次购买后整体前移，`entry_id` 不会。
- 开局菜单：直接读 vanilla 主菜单/选角色/大厅的 options（`AgentMenuSupport.TryCapture`），没有评分、由廿自己挑角色和进阶。

按 ta 的四个优化方向补的机械/兜底：

1. **落回自动继续**：`adv_choose` 落回后会再扫一遍无决策界面（领奖、开卡、离开已结束房间、单「继续/离开」界面），一路推到下一个真决策点，扫过的步骤记在返回的 `swept` 里。
2. **每界面有退出动作**：只有一个 proceed 选项的界面自动过，不再静默返回 `waiting:true`；商店货架也会补一个「离开商店」选项。
3. **假商人接货架**：事件里的假商人（`NFakeMerchant`）从「只能离开事件」改成走货架——先问开不开（`open_shop`/`proceed` 两阶段），开了按商品列选项，买完可关货架/离开。反射调它的 `OpenInventory`，不点坐标。
4. **开局工具**：主菜单/选角色/大厅阶段 `adv_next` 直接喂菜单选项，廿选完 `adv_choose` 走已有的 `sts2_choose` → `AgentMenuSupport.TryPress` 分派，能选角色、进阶、开局模式。

5. **跳过卡牌奖励真关屏**：`NCardRewardSelectionScreen` 的 `_completionSource` 在界面刚弹出时还是 null，直接点「跳过」会静默失败。改成沿继承链反射读 `_completionSource`/`_extraOptions`、调私有 `OnAlternateRewardSelected(skipIndex)`（照抄塔2参考项目，未就绪等 220ms 重试 3 次），失败才回退 ForceClick。
6. **通关结算自动前进**：`phase=game_over` 且有可点的继续按钮时自动 `sts2_proceed`，通关动画不用手动点。
7. **地图单节点自动进入**：地图只有 1 个可走节点（不是分叉口）时自动 `sts2_choose` 前进；只有 2+ 节点的分叉才交回廿选。

这几处都依赖具体类型名，跟游戏/推荐 mod 的版本绑得更紧了，升级 mod 要重新核对。

⚠ **部署要确认 dll 时间戳**：改动编译后必须把 `_build/mods/AiTeammate` 复制到 `A:/YX/Slay the Spire 2/mods/AiTeammate/`，否则游戏跑的还是旧 dll。2026-11-30 就踩过——skip 反射改动编译了却没部署，通关那把一直跑 16:34 旧版。

## 编译

```
cd D:\ds工作区2\dsh-sts2-advisor-mod
dotnet build AiTeammate.csproj `
  -p:Sts2Path="A:\YX\Slay the Spire 2" `
  -p:ModsPath="D:\ds工作区2\_build\mods" `
  -p:RitsuLibOffline=true -p:PckPackerEnabled=false -p:VariantTarget=0.114.0
```

- `-p:VariantTarget`：编译目标游戏版本，不传则自动读游戏 `release_info.json`；多版本分别编译会累加到 `lib/<版本>/`，loader 自动挑。
- `-p:RitsuLibOffline=true`：用游戏自带 STS2-RitsuLib，不联网还原。
- `-p:PckPackerEnabled=false`：本机缺 .NET 9 运行时，跳过本地化 PCK 打包（非必需）。
- **务必把 ModsPath 指向隔离目录**，否则 `CopyToModsFolderOnBuild` 会覆盖游戏真 mods。

产物落在 `_build/mods/AiTeammate/`：loader `AiTeammate.dll`、`AiTeammate.json`、`lib/0.113.0/AiTeammate.Content.dll`、`lib/0.114.0/AiTeammate.Content.dll`（两个版本变体各带 `compat-target.txt`）、`ai-teammate-variants.manifest`。loader 会按当前游戏版本挑 compatTarget ≤ 游戏版本的最新变体。要单独编某一版加 `-p:VariantTarget=0.114.0`（不传则自动读 `release_info.json`）。

## 安装

1. 关掉游戏（mod 加载在启动时）。
2. 把 `_build/mods/AiTeammate/` 整个目录复制到 `A:\YX\Slay the Spire 2\mods\AiTeammate\`。
   - 若游戏真 mods 里已有 AiTeammate，先备份或改名，别直接覆盖。
   - 依赖 STS2-RitsuLib，游戏里已装。
3. 启动游戏，进设置把 **Agent Bridge 开关打开**（`EnableAgentBridge` 默认 **false**，不开就连不上）。端口默认 26333，`AllowActions` 默认 true。
4. 保持 SpireStrategist 开启——它是结论的数据源。局内战斗出牌**必须**装一个战斗求解器：**XiaoSpireHint（小小姐的战斗提示）或 CombatSolver 二选一**，否则战斗没人打。CombatSolver 1.0.6（Rust 内核）很快：战斗一开始就算完并自动出牌，普通战几秒、精英/Boss 约 15 秒、上限 30 秒；旧版 0.51.3 慢且深层可能卡 round1。XiaoSpireHint 快但只支持 A0–A10。战斗期间 `adv_next` 返回 `waiting:true`，agent 用短超时（15）马上再轮询，不要久等。

## 工具一览（给 AI 玩家）

这个桥一共给 AI 玩家两类工具。玩一局的正常路径是 `adv_*`；`sts2_*` 是 AiTeammate 底座自带的底层工具，也能用，只是更费往返。

**推荐路径（省事、省 token）**

| 工具 | 效果 |
|---|---|
| `adv_status` | 连桥自检，CONNECTED / NOT CONNECTED |
| `adv_next` | 取一条本地算好的精简结论（局面一句 + 候选 `options[{index,label,score,note}]`）；游玩版无 `recommended` 箭头。调用前已自动扫完机械步骤（领奖、点开卡牌奖励、继续、开箱、开货架、离开房间、通关），列在 `swept` |
| `adv_choose {id,choice}` | 把选择发回游戏执行，随后自动继续扫到下一个决策点；回执 `swept` 列着走过的机械步骤，`recommended_*`/`score_delta` 事后对账 |
| `adv_note {text}` | 本局长期笔记（构筑 / Boss 对策） |

**底层工具（AiTeammate 底座自带，精细控制时用，效率低一些）**

- 看局面：`sts2_state`（原始快照）、`sts2_read`、`sts2_screenshot`。
- 做决定：`sts2_choose {index}`（点当前界面第 index 个选项）、`sts2_decide`（答 `ai_decision`）、`sts2_select_cards {indices}`（多选牌界面）。
- 战斗：`sts2_play_cards`、`sts2_play_card`、`sts2_end_turn`、`sts2_use_potion`、`sts2_discard_potion`。自动接管由游戏内的战斗求解器（XiaoSpireHint / CombatSolver）负责，不用工具去开。
- 推进/领奖：`sts2_proceed`、`sts2_claim_rewards`。
- 局与菜单：`sts2_start_run`、`sts2_continue_run`、`sts2_host`、`sts2_pause`、`sts2_resume`、`sts2_save`、`sts2_quit_to_menu`、`sts2_abandon`。
- 其它：`sts2_hello`、`sts2_wait`、`sts2_takeover`、`sts2_note`、`sts2_chat_send`、`sts2_chat_poll`、`sts2_set_nickname`、`sts2_quit_app`。

**哪个更高效**：日常爬塔用 `adv_next` → `adv_choose` 最省事——结论和机械步骤都打包好了。`sts2_*` 不带结论、不自动扫后续界面，每一步都要自己驱动，所以只在需要精细控制时才用。战斗别久等：求解器自动打（普通战几秒、精英/Boss 约 15 秒、上限 30 秒），`adv_next` 此时返回 `{"waiting":true,"reason":"already_served"}`，用短 `timeout_seconds`（15）立刻再轮询即可；想自己打用 `sts2_play_cards`，但通常比求解器慢。

## 协议

TCP 127.0.0.1:26333，UTF-8 行分隔 JSON（与 dsh-sts2 完全一致）。请求 `{"id":7,"token":"...","call":"adv_next","args":{...}}`，响应 `{"id":7,"ok":true,"result":{"text":"..."}}`。

- `adv_ping` → `{name,bridge_version,allow_actions,port,adv:true,decision_source}`。
- `adv_next` → 一条未消费结论 `{id,kind,situation,options:[{index,label,score,note,key}],recommended}`；同一 id 重复取返回 `{"waiting":true}`。kind 映射为 draft/route/event/combat/reward/shop/menu/upgrade/remove/transform/enchant。商店选项额外带 `entry_id`（稳定编号）与 `detail`（效果说明）。开启 actions 时，调用前会先把无决策界面扫一遍（领金币/药水、点开卡牌奖励并等它切到选牌页、离开已结束房间、单「继续」界面、开/领宝箱、自动打开商店货架），这些机械步骤列在返回的 `swept` 字段里；战斗界面绝不插手（CombatSolver 管）。跳过卡牌奖励改走游戏自己的入口（反射调 `OnAlternateRewardSelected`），不再出现「显示跳过却没关屏」。
- `adv_choose` → `{id,choice}`（商店可用 `{id,entry_id}`）：把廿选的 index 转成 `sts2_choose`。落盘结论里 `card:N` → `index=N`、`alternative:N` → `skip=true`；内存结论（menu-/route-/sel-/shop- 开头的 id）index 已对齐，直接当游戏 index 传。商店多买时传 `entry_id` 更稳——买一次后所有 index 会前移一格。执行后自动再扫一遍机械步骤推到下一决策点。药水栏满时奖励不会卡住——no-op 会被识别并跳过，不替换药水。
- `adv_note` → `{text}`，复用 AgentNotes 长期笔记。

## 游玩版开关（mod 侧 AiTeammate 设置）

游玩版的「先选后看分」由这两个开关控制，都在 mod 侧处理，不在 DSH 插件侧过滤：

- `SuppressRecommended`（默认 **true**）：true 时 `adv_next` 去掉 `recommended` 箭头，逼廿先自己选；false 时恢复箭头（参观版行为）。
- `HideScores`：true 时去掉每个选项的 `score` 和 note，**但保留 `★卡牌评分 X 胜率 Y%` 那句**——CardProbMod 的通用胜率评级是游玩版的保底参考，不随分数一起关。false 时全部显示。

`adv_choose` 的事后对账字段（在回执里）：`recommended_index` / `recommended_label`（mod 原本会选哪个）、`yours_matches_recommended`（和廿选的是不是同一个）、`score_delta`（廿选的那项分数减推荐项分数，正=廿选的更高）。对账**只在选完以后告知**，不修改廿已经做出的选择。

## index 对齐

adv_next 给的 index 一律对齐到游戏 snapshot options 的顺序，adv_choose 直接把 choice 当游戏 index 用。已验证对齐：选牌/draft、rest 的 HEAL/SMITH、route 的节点、`(col,row)`→地图节点。升卡/移除走卡名匹配（`TrySelectionAdvice`），不再用 evaluation 的序号——那个和牌位对不上。重名的牌按「同名出现次序」逐个配对（`slotsByName` + `usedSlots`），打击/防御升卡场景当垃圾让位、删牌/变牌场景优先；已升级的 `X+` 当不同牌。商店按 kind+name 对货架格位，先剥掉 label 的 ` [N gold]` 后缀；货架条目另带稳定 `entry_id`，多买时按它点，别沿用旧 index（买一次就整体前移一格）。

## 前置

- 游戏 v0.113.0 或 v0.114.0（每个变体目录有 `compat-target.txt`；SpireStrategist 内有 `NativeApi.MatchesGame` 硬校验，换更大版本要重新核对反射类型名）。
- dotnet SDK 10（本机 10.0.404 可用，编译目标 net9.0）。
- SpireStrategist 写结论的路径：`%APPDATA%/SlayTheSpire2/SpireStrategist/latest-decision.json`。
