# 让 AI 玩《杀戮尖塔 2》：只看结论，做取舍

一套给 DeepSeek Harness（DSH）用的游戏插件 + 游戏侧桥接 mod。让 agent 玩 Slay the Spire 2。**不看画面、不截图、不点坐标**——游戏侧把盘面算成一条精简结论，agent 读一条、挑一个、发回去。

## 分工

分工是使用者定的，核心是「眼睛贵，接口便宜」：

- agent 只做两件事：**选路线**、**在选牌/事件/营火/商店里做取舍**。
- 战斗出牌交给游戏里的战斗求解器自动打——**XiaoSpireHint（小小姐的战斗提示）或 CombatSolver 二选一**，agent 不插手。没有其中一个，局内战斗就没人打。
- 盘面、候选、评分全在本地算好；agent 只收结论，不读原始盘面、不逐张推理。

一次取舍就是一问一答：`adv_next` 拿结论 → 挑一个 → `adv_choose` 发回去。

## 实测表现

- 一局三幕全通（含两个 Boss）：**2 小时以内 / 约 30M token**——按低谷定价算，相当于每小时约 0.7 元。
- 战斗求解器（CombatSolver 1.0.6 起用 Rust 内核，很快）：战斗一开始就算完并自动出牌；普通战几秒内、有复杂战损约 5 秒、精英 / Boss 也就 15 秒左右，上限不超过 30 秒。战斗期间 `adv_next` 会返回 `{"waiting":true,"reason":"already_served"}`——**这时别 sleeps 久等，用短 `timeout_seconds`（15 就够）立刻再轮询**，战斗一结束下一个真决策点就出来了。
- 优化后机械步骤全部自动化，不占 agent 的往返：领金币/药水、开卡牌奖励、跳过选牌、离开奖励界面、开/领宝箱、单节点地图自动前进、通关结算自动前进。只有真正的分叉口和取舍点才交给 agent。战斗不归 agent 管，也不要为它等待太久。

## 两个组件

| 组件 | 作用 |
| --- | --- |
| `dsh-sts2-advisor/` | DSH 插件。四个工具 `adv_status` / `adv_next` / `adv_choose` / `adv_note`，只负责把结论喂给 agent、把取舍发回游戏。 |
| `dsh-sts2-advisor-mod/` | 游戏侧 C# mod。开本机 TCP 桥，把各推荐 mod 的结论收敛成统一格式，并把机械步骤自动化。 |

传输层是本机 `127.0.0.1:26333` 的 UTF-8 行分隔 JSON（沿用 dsh-sts2 的桥），一行一个请求/响应，token 可选。

## AI 玩家的工具说明与效率

给 AI 玩家两类工具。正常爬塔走前一类最省事；后一类能精细控制，但更费往返。

- **推荐：`adv_*`（结论 + 自动化打包）**：`adv_status` 自检；`adv_next` 取一条本地算好的精简结论（局面一句 + 候选 `options[{index,label,score,note}]`），调用前已自动扫完无决策的机械步骤、列在 `swept`；`adv_choose {id,choice}` 把选择发回执行、随后自动扫到下一个决策点、回执给事后对账；`adv_note {text}` 记本局笔记。
- **底层：`sts2_*`（AiTeammate 底座自带，效率低一些）**：看局面 `sts2_state` / `sts2_read` / `sts2_screenshot`；做决定 `sts2_choose {index}` / `sts2_decide` / `sts2_select_cards {indices}`；战斗 `sts2_play_cards` / `sts2_play_card` / `sts2_end_turn` / `sts2_use_potion` / `sts2_discard_potion`（战斗自动接管由游戏内求解器负责，不用工具开）；推进领奖 `sts2_proceed` / `sts2_claim_rewards`；局与菜单 `sts2_start_run` / `sts2_continue_run` / `sts2_host` / `sts2_pause` / `sts2_resume` / `sts2_save` / `sts2_quit_to_menu` / `sts2_abandon` / `sts2_quit_app`；其它 `sts2_hello` / `sts2_wait` / `sts2_takeover` / `sts2_note` / `sts2_chat_send` / `sts2_chat_poll` / `sts2_set_nickname`。

**哪个更高效**：`adv_*` 把结论和机械步骤（领金币/药水、开卡牌奖励、按继续、开箱、开货架、离开房间、通关进下一幕）都打包了，用它们最省往返。`sts2_*` 可用、给你精细控制，但不带结论、不自动扫后续界面，每一步都得自己驱动——只在确实需要精细控制时才用。战斗别久等（求解器自动打、普通战几秒、精英/Boss 约 15 秒、上限 30 秒）：`adv_next` 此时返回 `{"waiting":true,"reason":"already_served"}`，用短 `timeout_seconds`（15）立刻再轮询；想自己打用 `sts2_play_cards`，但通常比求解器慢。能少手动就少手动，手动能过，但会把做好的自动化白费掉。

## 结论从哪来

结论源全在游戏本地算，mod 只负责取回来喂给 agent：

- **事件 / 抓牌 / 营火**：读 SpireStrategist 落盘的 `latest-decision.json`。
- **地图路线**：SpireStrategist 不落盘，反射调它自己的 `RouteAdapter.Preview` 现算，按 `(col,row)` 对齐到游戏地图节点 index。
- **升卡 / 删牌 / 变牌**：SpireStrategist 只写进 session 的 `selection_advice` jsonl，读最近记录，按卡名对齐到游戏牌位 index（直接按序号会升错卡；重名牌按同名出现次序逐个配对）。
- **卡牌评分**：反射读 CardProbMod 的 `CardDatabase.Data`，作为抓牌选项的补充信息。SpireStrategist 懂流派、是主推荐；CardProbMod 只是全角色通用胜率表，没有流派概念，只作辅助。
- **商店**：读 SpireStrategist 的 `shop_preview`，按「卡名 + 类型」对到货架格位；条目带稳定 `entry_id` 和效果说明。
- **开局菜单**：直接读原版主菜单 / 选角色 / 大厅的 options，没有评分，由 agent 自己挑角色和进阶。

统一结论格式：`{id, kind, situation, options:[{index,label,score,note,key}], recommended}`。无新结论返回 `{"waiting":true}`。

## 参观版 / 游玩版（两套并存）

同一套 mod + 插件有两个用法，代码分开存放，互不覆盖：

| 版本 | 目录 | 用法 |
| --- | --- | --- |
| 参观版 | `dsh-sts2-advisor-visit/` / `dsh-sts2-advisor-mod-visit/` | `adv_next` 直接给出 `recommended` 箭头，agent 跟着推荐走。适合观摩「AI 按最优解游玩」。 |
| 游玩版 | `dsh-sts2-advisor/` / `dsh-sts2-advisor-mod/`（即本仓库主体） | **先选后看分**：`adv_next` 不给箭头，只给选项和分数；agent 自己挑，`adv_choose` 回执里才告诉你「mod 原本推荐哪个、你选的是不是同一个、差了多少分」。事后对账，不改主意。 |

游玩版对账回执字段（跟在 `adv_choose` 的返回里）：

- `recommended_index` / `recommended_label`：mod 原本会选的那个。
- `yours_matches_recommended`：你选的是不是同一个。
- `score_delta`：你选的那项分数减推荐项分数（正=你选的更高）。

游玩版两个开关（在 mod 的 `AiTeammate` 设置里，不在 DSH 插件侧过滤）：

- `SuppressRecommended`（默认 true）：藏起 `recommended` 箭头，逼自己先选。
- `HideScores`：藏起分数和 note，**但保留 `★卡牌评分 X 胜率 Y%` 那句**——CardProbMod 的通用胜率评级是游玩版的保底参考，就算把推荐方的分数全关了也还能看。

## 借鉴过的项目和模组

按借鉴程度列，全部致谢：

- [YuWan886/dsh-sts2](https://github.com/YuWan886/dsh-sts2)（MIT）——桥接传输层的来源。插件的 `lib/bridge.js` 逐字抄自这里，只把 `call` 名和工具集换成「只看结论」那一套。原插件 33 个工具里只保留喂结论和取舍，读原始盘面、逐张出牌、自动接管整局的全砍掉。
- [YuWan886/STS2-AiTeammate](https://github.com/YuWan886/STS2-AiTeammate)（MIT）——桥接 mod 的底座。**本 mod 是整个项目原样搬来的完整副本，只改了 8 个文件**：新增 `AgentAdvisorTools.cs`，改 `AgentToolExecutor.cs` / `AgentActions.cs` / `AgentSnapshot.cs` / `RoomPatches.cs` / `AiSettings.cs` / `AiSettingsPage.cs` / `README.md`。其余代码、patch、资源、本地化、构建脚本全部沿用上游，保留其 MIT 授权（mod 目录的 `LICENSE`，署名 YuWan_SAMA）。意味着上游自带的常驻 Harmony patch 也一并带进来了——`RoomPatches.cs` 的改动正是为了修其中一个 patch 和战斗求解器的丢牌冲突（见「已知边界」）。
- [Abstruck-Studio/dsh-sts2](https://github.com/Abstruck-Studio/dsh-sts2)——塔2 完整方案。借鉴了它的假商人接货架写法（`NFakeMerchant` 反射调私有 `OpenInventory`）、跳过卡牌奖励真关屏（`OnAlternateRewardSelected` 沿继承链反射）、以及奖励屏 `picks:[]` 真关屏的思路。
- [ouya-1/dsh-SpireLink](https://github.com/ouya-1/dsh-SpireLink)——塔1 方案（ModTheSpire / Java）。借鉴了它的不变式「每个界面至少有一个退出动作，绝不静默返回空」、宝箱 `open_chest` 唯一动作、商店/选牌「净化一击式」选完即关屏。塔1 没有假商人，这部分没搬。
- BV1ugWi61Ehi（B站视频）——最初的分工参照：本地 `solver.py` 算、agent 读结论。思路沿用，但没扒它的 solver（那是塔1的）。

## 前置 mod / 环境

游戏侧必须装这几个（支持 v0.113.0 / v0.114.0，loader 按游戏版本自动挑变体）：

| 前置 | 版本 | 作用 | 必需 |
| --- | --- | --- | --- |
| STS2-RitsuLib | 0.6.11 | 共享 mod 框架库，AiTeammate 底座依赖 | 必需 |
| SpireStrategist | 0.6.87 | 主推荐源（选牌/路线/事件/营火/商店），懂流派 | 必需 |
| CardProbMod | 1.0.0 | 卡牌胜率评分，抓牌时的辅助信息 | 可选 |
| CombatSolver | 1.0.6（Rust 内核；旧版 0.51.3 也可用但慢） | 战斗路线异步求解、自动出牌，很快 | 二选一 |
| XiaoSpireHint | 0.1.32 | 战斗提示/求解，仅支持 A0–A10，速度更快 | 二选一 |

CombatSolver 和 XiaoSpireHint 用其中一个即可。战斗都很快：战斗一开始就算完并自动出牌，普通战几秒、精英/Boss 约 15 秒，上限 30 秒。战斗期间 `adv_next` 返回 `waiting:true`，用短超时（15）马上再轮询，不要久等。旧版 CombatSolver 曾卡在 round1，1.0.6 已解决；XiaoSpireHint 快但只到 A10。

运行环境：DSH ≥ 0.2.3-alpha.2、Node.js ≥ 22（DSH 自带）、dotnet SDK 10（编译 mod，目标 net9.0）。

## 安装

**插件**：DSH 设置 → 插件 → 从本地目录安装，选 `dsh-sts2-advisor/`。配置在 profile 里加一条：

```yaml
- id: sts2-advisor
  name: 'dsh-sts2-advisor'
  config:
    host: '127.0.0.1'
    port: 26333
    token: ''
    requestTimeoutMs: 60000
```

**mod**：关掉游戏（dll 启动时加载），把编译产物 `dist/AiTeammate/` 整个复制到 `<游戏目录>/mods/AiTeammate/`，再开游戏，进设置把 **Agent Bridge 开关打开**（`EnableAgentBridge` 默认 false，不开就连不上）。端口默认 26333，`AllowActions` 默认 true。

⚠️ 改完 C# 一定要重新编译 **并重新复制 dll 到游戏目录**，否则游戏跑的还是旧 dll。这个坑踩过：skip 反射改动编译了却没部署，一整局都跑旧版。

## 编译

```
cd dsh-sts2-advisor-mod
dotnet build AiTeammate.csproj \
  -p:Sts2Path="<你的游戏目录>" \
  -p:ModsPath="<一个隔离的编译输出目录>" \
  -p:RitsuLibOffline=true -p:PckPackerEnabled=false -p:VariantTarget=0.114.0
```

- `RitsuLibOffline=true`：用游戏自带 RitsuLib，不联网还原。
- `PckPackerEnabled=false`：本机缺 .NET 9 运行时，跳过本地化 PCK 打包（非必需）。
- `VariantTarget`：要编译哪个游戏版本的变体；不传会读游戏 `release_info.json` 自动检测。多版本可分别编译，产物按 `lib/<版本>/` 分目录，loader 自动挑匹配的一个。
- `ModsPath` 务必指向隔离目录，否则编译会自动覆盖游戏真 mods。

插件侧自检：`cd dsh-sts2-advisor && npm run check`（node --check + node --test，协议测试用内存假 TCP 桥，游戏没开也能跑）。

## 接口与自动化细节（2026-12-02）

按真实游玩反馈补齐的九点，重点是「让裸动作也享受自动化、报错直接告诉该用哪个工具」：

- **裸 `sts2_*` 动作也跑机械 sweep**：以前自动前进（单线路、 lone「继续」、领奖）只挂在 `adv_*` 路上，走 `sts2_choose` 这类原始动作享受不到。现在 sweep 放到动作执行的公共出口，`sts2_choose` / `sts2_select_cards` / `sts2_proceed` 之后同样自动推进；`RunActionAsync` 本身不 sweep（sweep 内部调它），不会递归。
- **报错带 `use:` 提示**：阶段用错时不再只说「你错了」——`combat` 提示 `sts2_play_cards`、`ai_decision` 提示 `sts2_decide`、多选牌界面提示 `sts2_select_cards {indices:[...]}`。
- **超时语义**：`adv_choose` 等待下一次可操作超时时，回执带 `committed:true` + `state_unknown:true`，明确告诉调用方「动作已下发、只是后续状态没等到」，不用再猜。
- **`map_empty` 结构化**：地图没有可走节点时除 notes 外，快照带 `blocked_by:"map_empty"` 和 `retry:"sts2_wait"`。
- **跨存档保护**：SpireStrategist 把结论写在一份全局 `latest-decision.json`，别的存档会覆盖它。现在读结论前先比对角色 / 幕 / 进阶 / 楼层，对不上就返回 `decision_stale`「这不是当前局的推荐」，不递错误局势。
- **商店 index 会漂移，改用 `entry_id`**：快照列货架是「只要还有货的条目」，买掉一项它就从列表里消失，后面所有 `index` 整体前移一格——按旧编号点会买错东西。游戏本身给每个条目分配了稳定编号（`MerchantEntry.Id`，`MerchantInventory.Setup()` 一次性编号，购买不改），现在暴露成 `options[].entry_id`；`sts2_choose {entry_id:N}` / `adv_choose {entry_id:N}` 都支持按它买，买多次也不会错位。
- **商店条目带效果说明**：以前只有 `label: "relic: 节日拉炮 [201 gold]"`，agent 只能比价格，看不出值不值得买。现在每个条目带 `detail`——遗物/药水给 `DynamicDescription`，卡牌给卡面全文加词缀侧边栏，删牌给固定说明。
- **控制字符**：游戏本地化文本里夹着 `\u000B`/`\uFEFF` 之类字符，`CleanText` 原来只清 `\s`（.NET 正则不覆盖这些），原样进 JSON 会让调用方 `JSON.parse` 崩在 `Bad control character`。现在先统一替换成空格。
- **第三幕通关自动收尾**：结算 / 建筑师结局界面自动推进；没有活的「继续」按钮时自动 `sts2_quit_to_menu` 返回主菜单，不卡在死掉的通关界面。
- **无求解器时显式提示**：结论的 state 里 `combatSolverAvailable=false` 时，`adv_next` 回执带 `hint`「战斗没有求解器，出牌得你自己来」，不让 agent 干等。
- **商店出不去（两次修，根因不同）**：买完东西后 `sts2_proceed` 一直回 `Closed shop inventory` 却走不掉。
  1. 第一次：关货架时点 `%BackButton`，而购买触发的 `BlockInput()` 会把这个按钮禁用，点 disabled 按钮没反应、`IsOpen` 永远 true。修法：关货架直接调 public 的 `invNode.Call("Close")`（不看按钮状态），若仍开着再 `UnblockInput()` + 点货架自己的 back 兜底，最后校验 `IsOpen`——还开着就报失败，绝不假成功。
  2. 第二次（真凶）：`ProceedShop` 已经关成功了，是紧接着的 sweep 又把它打开——sweep 看到 `phase=shop` 里有 `open_shop` 选项就无条件点，于是关掉、自动打开、关掉、自动打开。修法：自动开货架改成**每层商店只开一次**（静态去重键 `floor:room`）；已经开过又看到货架是关的，说明在往外走，直接点 `proceed` 离开，一次调用就走掉。

## 已知边界

- 游戏版本绑得紧（目前编译了 v0.113.0 / v0.114.0 两个变体，loader 自动挑匹配的；换更大的版本要重新编译并核对反射用的类型名）。
- 卡包二选一（`bundle_select`）这类界面 SpireStrategist 不出推荐，会返回 `waiting`，由 agent 自己看牌选。
- 污浊药水投掷给商人换钱需要拖拽（`sts2_drag`），目前没有这个工具。
- 机械步骤已自动化，但版本更新导致游戏界面结构变化时，个别步骤可能需要重新适配。
- **战斗求解器丢牌异常卡顿（已修）**：根因是上游 `FromHandAiPatch` 在 dsh 持续调桥（`AgentWatching=true`）时，把战斗里的手牌选择 park 成没人应答的 `hand_select` 决策，抢了求解器丢牌要用的同一个 `CardSelectCmd.FromHand` 通路，求解器反复重试就卡住。修法：在 `FromHandAiPatch.Prefix` 开头加 `if (CombatManager.Instance.IsInProgress) return true;`，战斗中的手牌选择直接放行给原版 UI。战斗外的删牌/升卡/变牌走 `FromDeck*` 通路，仍照常 park 给 agent，不受影响。未装本 mod 前无此问题。已编译部署，待实战验证。

## 许可

插件传输层与桥接 mod 底座均来自 MIT 项目（见上文致谢），保留原 LICENSE。本次新增的 `adv_*` 结论喂取与机械步骤自动化代码随本仓库一并开源。
