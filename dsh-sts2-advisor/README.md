# dsh-sts2-advisor

廿的杀戮尖塔2插件：**先选后看分**（游玩版）。

分工是 ta 定的——廿只抓牌、选路线；出牌交给本地 mod 的求解器。眼睛贵，接口便宜：读盘面和算分都在本地做，廿这边只收到结论，挑一个发回去。

本目录是**游玩版**：`adv_next` 不给推荐箭头，廿自己先选；`adv_choose` 回执里才告诉廿 mod 原本推荐哪个、差多少分——事后对账，不改主意。想要「跟着推荐走」的参观版，见同仓库的 `../dsh-sts2-advisor-visit/`。

- 本插件不读原始盘面、不逐张推理、不出牌。
- 传输沿用 dsh-sts2 的桥：本机 TCP、行分隔 JSON。桥接 mod 见同仓库的 `../dsh-sts2-advisor-mod/`。
- **局内出牌不靠本插件，靠游戏里的战斗求解器**（XiaoSpireHint「小小姐的战斗提示」或 CombatSolver，二选一）。本插件只管选路和取舍，战斗交给它们自动打。

## 工具（只有四个）

| 工具 | 作用 |
| --- | --- |
| `adv_status` | 连接自检：CONNECTED / NOT CONNECTED。 |
| `adv_next` | 阻塞到游戏侧算出一条推荐结论，返回精简结论（局面一句、候选+评分+说明）。游玩版**不含** `recommended` 箭头。`timeout_seconds` 1–55。 |
| `adv_choose` | 把廿的取舍发回去：`{id, choice}`。mod 执行，回执里附带对账：mod 原本推荐哪个、你选的是不是同一个、差了多少分。 |
| `adv_note` | 记本局长期笔记（构筑方向 / Boss 对策），mod 侧保存。 |

廿侧的循环就一句：`adv_next` 拿结论 → 挑一个 → `adv_choose` 发回去。战斗出牌不经过廿。

### 给 AI 玩家：每个工具到底该怎么用（重要）

这四个 `adv_*` 工具是玩这个游戏的**推荐接口**，但不是唯一接口。游戏侧还有一整套底层的 `sts2_*` 工具可以用（见下面的对照表）。区别是效率：`adv_*` 把"本地算好的结论"和"机械步骤自动化"打包在一起，用它们最省事；`sts2_*` 给你精细控制，但每一步都得自己驱动。能少手动就少手动——手动能过，但会把我们做好的自动化白费掉。

| 工具 | 什么时候调 | 它替你做了什么 | 你只管 |
|---|---|---|---|
| `adv_status` | 开局第一下，或怀疑游戏断了 | 连一下桥，返回 CONNECTED / NOT CONNECTED | 看连没连上 |
| `adv_next` | 每次轮到廿做决定（选牌/路线/事件/营火/商店/开局） | 返回一条精简结论：局面一句、候选 `options[{index,label,score,note}]`（商店另带 `entry_id` 稳定编号与 `detail` 效果说明）；**调用前已把无决策的机械步骤全扫完**，列在 `swept` 里 | 读结论，**自己挑一个** index（商店可挑 `entry_id`） |
| `adv_choose` | 拿到结论、挑好之后 | 把选择发给游戏执行，随后**自动继续扫**到下一个真决策点；回执里 `swept` 列着它替你走过的步骤，`recommended_*` / `score_delta` 事后告诉廿 mod 本来会选哪个 | 发一次 `{id, choice}`，然后看回执 |
| `adv_note` | 想记本局构筑/Boss 对策 | mod 侧长期保存 | 写一句 ≤300 字的笔记 |

底层工具（`sts2_*`，AI 也能用，只是效率低一些）：

| 工具 | 效果 | 什么时候值得用 |
|---|---|---|
| `sts2_state` | 原始盘面快照（phase/options/run/deck/地图…） | 想看细项、`adv_next` 的精简结论不够时 |
| `sts2_choose {index}` | 直接点当前界面的第 index 个选项 | 你已经看懂局面、只想快速落一个动作，不需要推荐结论 |
| `sts2_proceed` | 推进当前房间/界面 | 手动过「继续」、离店、离开奖励屏 |
| `sts2_play_cards` / `sts2_end_turn` | 手动出牌 / 结束回合 | 想自己打某一场战斗，而不用求解器 |
| `sts2_decide` | 回答 `ai_decision` 阶段的决策 | 战斗里被要求手动拍板时 |
| `sts2_claim_rewards` | 领取一批奖励 | 想手动控制领哪些奖 |
| `sts2_select_cards {indices}` | 在多选牌界面选牌 | 升级/删牌/变牌时精细指定 |

**哪个更高效**：日常爬塔走 `adv_next` → `adv_choose` 最省事——它把"本地算好的结论 + 机械步骤自动化"打包了，领金币/药水、点开卡牌奖励、按继续、开箱领遗物、开商店货架、离开房间、通关进下一幕这些都不用你管，回执 `swept` 里列着它替你走过的步骤。`sts2_*` 可用，但它们不带结论、不自动扫后续界面，每一步都要你自己驱动，所以更费往返——除非你确实需要精细控制，否则优先 `adv_*`。

几个注意点：

- **战斗期间别久等**：求解器自动打，普通战几秒、精英/Boss 约 15 秒、上限 30 秒。`adv_next` 此时返回 `{"waiting":true,"reason":"already_served"}`——用短 `timeout_seconds`（15 就够）立刻再轮询，战斗一结束下一个决策点就出来。想自己打就用 `sts2_play_cards`，但那通常比求解器慢。
- **回执说 phase=combat 或停在「继续」/地图**：机械步骤还没走完或战斗在进行，直接再 `adv_next` 就接上了。
- **`adv_choose` 只发一次**：它内部会扫后续界面，重复发同一 id 不会更快。
- **`{"waiting":true}`（无 reason）**：这条结论已经取过了（`already_served`），不是失败——到下一个决策点再取。

战斗很快（求解器 1.0.6 Rust 内核：普通战几秒、精英/Boss 约 15 秒、上限 30 秒）。战斗期间 `adv_next` 返回 `{"waiting":true,"reason":"already_served"}`，这时**不要久等**——用短 `timeout_seconds`（15 就够）立刻再轮询，战斗一结束下一个决策点就冒出来。

## 推荐结论格式（adv_next 返回的 text）

游戏侧 mod 把结论编码成一行 JSON 字符串，放在 `result.text` 里：

```json
{
  "id": "rec-17",
  "kind": "draft",
  "situation": "第 2 层战后三选一；血 48/70；下一节点精英",
  "options": [
    { "index": 0, "label": "闪电连击", "score": 8.4, "note": "清杂兵快，配合现有遗物" },
    { "index": 1, "label": "铁壁",     "score": 6.1, "note": "精英战稳，但拖节奏" },
    { "index": 2, "label": "灵光一闪", "score": 5.8, "note": "赌后期" }
  ],
  "recommended": 0
}
```

游玩版里 `recommended` 这个字段**不出现**（mod 的 `SuppressRecommended` 默认 true）。想显示箭头就把该开关设 false。

- `id`：这条推荐的标识。廿 `adv_choose` 时原样带回，mod 用它拒绝过期选择。
- `kind`：`draft`（抓牌）/ `route`（选路）/ `event`（事件）/ `combat`（战斗，通常自动打不需要廿）/ `reward` / `shop`。

商店结论的每个选项还带两个字段：`entry_id`（游戏分配的稳定编号，买完不会变）和 `detail`（这件东西干什么用——遗物/药水的效果文本、卡牌全文）。买东西用 `entry_id` 比 `index` 稳：每买一次，`index` 会整体前移一格。
- `situation`：局面一句话，廿不读原始盘面，全靠这句。
- `options[].note`：mod 给的每个候选的一句话理由。
- `recommended`：mod 的首选索引；廿可以照抄，也可以自己挑。

没有新结论时返回 `{"waiting":true}`，`adv_next` 到时即回，廿可以再等或做别的。

`adv_choose` 的回执在对账字段里告诉廿「mod 原本推荐哪个」：

```json
{
  "ok": true,
  "recommended_index": 1,
  "recommended_label": "铁壁",
  "yours_matches_recommended": false,
  "score_delta": 2.3
}
```

- `recommended_index` / `recommended_label`：mod 原本会选的那个。
- `yours_matches_recommended`：廿选的是不是同一个。
- `score_delta`：廿选的那项分数减推荐项分数（正=廿选的更高）。

这只是事后对账，mod 不会改廿已经做出的选择。

## 桥接协议（游戏侧 mod 要实现的部分）

和 dsh-sts2 完全同一套传输层，只是 `call` 名字换成 `adv_*`。

**传输**：`127.0.0.1:<port>`（默认 26333），UTF-8，一行一个 JSON 对象。

**请求**（dsh → mod）：
```json
{"id":1,"token":"optional","call":"adv_next","args":{"timeout_seconds":25}}
```

**响应**（mod → dsh）：
```json
{"id":1,"ok":true,"result":{"text":"{...推荐结论 JSON 字符串...}"}}
```
失败：
```json
{"id":1,"ok":false,"error":"No pending recommendation."}
```

**mod 必须实现的 call**：

- `adv_ping` — 返回任意文本，证明桥活着。`adv_status` 用它。
- `adv_next` — 等到有一条未消费的推荐结论，返回上面那个 JSON 字符串；超时返回 `{"text":"{\"waiting\":true}"}`。同一条结论在被 `adv_choose` 消费前不要重复返回。
- `adv_choose` — 参数 `{id, choice}`。校验 id 未过期，把 choice 交给本地求解器/自动战斗逻辑执行，返回 `{text:"accepted"}` 或错误。
- `adv_note` — 参数 `{text}`，本局保存，成功返回 `{text:"saved"}`。

**别的 mod 怎么接**：现有的抓牌推荐 / 路线推荐 / 自动战斗 mod 不用改算法，只要在外面包一层，把它们算好的候选按上面的 `adv_next` 格式吐出来、把 `adv_choose` 的选择喂回去就行。这就是预留的适配接口。

## 安装

桌面端：设置 → 插件 → 从本地目录安装，选本目录。装完重启 DSH。

命令行（web / headless profile）：
```sh
dsh plugin --profile <name> add -w ./dsh-sts2-advisor
```

配置在 profile 的 `cordis.patch.yml`（`cordis.patch.yml` 会自动插入，id 为 `sts2-advisor`）：
```yaml
- id: sts2-advisor
  name: 'dsh-sts2-advisor'
  config:
    host: '127.0.0.1'
    port: 26333        # 和游戏侧桥一致
    token: ''          # 可选，两边一致
    requestTimeoutMs: 60000
```

## 前置

- DSH ≥ 0.2.1-rc.5，`engines.dsh` 限定 `0.2.x`。
- Node.js ≥ 22（DSH 自带即可）。
- 游戏侧的桥接 mod（待做，见「桥接协议」）。没有它，四个工具里只有 `adv_status` 能回 NOT CONNECTED。

## 验证

```sh
cd dsh-sts2-advisor
npm run check       # node --check + node --test
```

协议测试用内存里的假 TCP 桥，起在游戏没开的情况下也能跑。

## 关于底座

传输层 `lib/bridge.js` 逐字抄自 [YuWan886/dsh-sts2](https://github.com/YuWan886/dsh-sts2)（MIT），只把 `call` 名和工具集换成廿的「只看结论」那一套。原插件 33 个工具里廿只用得着喂结论和取舍，其余（读原始盘面、逐张出牌、自动接管整局）全砍掉——那正好是 ta 不想让廿花 token 的地方。
