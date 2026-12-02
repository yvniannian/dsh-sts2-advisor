using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using AiTeammate.AiTeammateCode.Compat;
using AiTeammate.AiTeammateCode.Settings;

namespace AiTeammate.AiTeammateCode.Agent;

/// <summary>
/// The advisor bridge: adv_* calls feed dsh a finished recommendation (candidates + scores +
/// reason) and apply dsh's pick through the game's own action dispatcher. dsh never sees the raw
/// board and never reasons about individual cards.
///
/// Two sources of a finished recommendation:
///  - most screens: SpireStrategist's journal file %APPDATA%/SlayTheSpire2/SpireStrategist/
///    latest-decision.json (written atomically for cards / events / rest / upgrade).
///  - the act map: SpireStrategist does NOT persist its route evaluation; it only paints it on
///    its panel. We call its own public record-producing entry (RouteAdapter.Preview) by
///    reflection and align the result to the game's map-node index. No compile-time reference to
///    SpireStrategist (its types are internal) and no Harmony patch / patch-timing dependency.
/// </summary>
internal static class AgentAdvisorTools
{
    private const string DecisionFile = "SlayTheSpire2/SpireStrategist/latest-decision.json";
    // CardProbMod's card-rating line stays visible even when HideScores trims the advisor's own
    // scores/notes. It is the floor reference the player still gets in play mode.
    private const string CardRatingMarker = "★";
    private static string? _servedId;
    private static readonly object Sync = new();

    // 最近一次吐给 agent 的完整结论，adv_choose 落完后用来对账（它原本推荐哪个、差多少分）。
    // 分数不重算，只是一份未被开关裁剪的副本。
    private static JsonObject? _pendingFull;

    private static string DecisionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        DecisionFile.Replace('/', Path.DirectorySeparatorChar));

    private static string SessionDir => Path.GetDirectoryName(DecisionPath) ?? "";

    private readonly record struct CardProbInfo(float Score, float WinRate, float PickRate, string Rank);

    /// <summary>
    /// CardProbMod's public win-rate table (CardDatabase.Data) is loaded at game start. Read it by
    /// reflection so we have no compile-time dependency on that mod. It is supplementary info only:
    /// an all-character win rate, no archetype awareness — SpireStrategist stays the primary source.
    /// </summary>
    private static Dictionary<string, CardProbInfo> ReadCardProb()
    {
        var result = new Dictionary<string, CardProbInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Type? dbType = null;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                dbType ??= a.GetType("CardProbMod.CardDatabase");
                if (dbType != null) break;
            }
            var data = dbType?.GetField("Data", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(null);
            if (data is not System.Collections.IEnumerable pairs) return result;
            foreach (var p in pairs)
            {
                var pt = p?.GetType();
                if (pt == null) continue;
                var key = pt.GetProperty("Key")?.GetValue(p) as string;
                var val = pt.GetProperty("Value")?.GetValue(p);
                if (string.IsNullOrEmpty(key) || val == null) continue;
                var vt = val.GetType();
                float Num(string f) { try { return Convert.ToSingle(vt.GetField(f)?.GetValue(val)); } catch { return 0; } }
                var rank = "";
                try { rank = vt.GetProperty("RankLabel")?.GetValue(val) as string ?? ""; } catch { }
                result[key] = new CardProbInfo(Num("Score"), Num("WinRate"), Num("PickRate"), rank);
            }
        }
        catch { /* mod absent or shape changed: simply omit the supplementary field */ }
        return result;
    }

    private static bool CardProbFor(string label, Dictionary<string, CardProbInfo> table, out CardProbInfo info)
    {
        info = default;
        var name = label.Trim().TrimEnd('+', '＋').Trim();
        return table.TryGetValue(name, out info);
    }

    /// <summary>
    /// Shared finish for every conclusion. Stash the full (untrimmed) version for adv_choose
    /// reconciliation, then apply the two display switches to the copy actually returned:
    /// SuppressRecommended drops the top-level recommended index; HideScores drops each option's
    /// score and note. The switches live mod-side so the plugin never has to parse/rebuild JSON.
    /// </summary>
    private static AgentToolResult Finish(JsonObject payload, JsonArray options, int recommended)
    {
        var full = new JsonObject
        {
            ["id"] = payload["id"]?.DeepClone(),
            ["recommended"] = recommended,
            ["options"] = options.DeepClone(),
        };
        lock (Sync) _pendingFull = full;

        var suppress = false;
        var hideScores = false;
        try
        {
            suppress = AiSettingsStore.Current.SuppressRecommended;
            hideScores = AiSettingsStore.Current.HideScores;
        }
        catch { /* settings unavailable: keep the default (show everything) */ }

        if (hideScores)
        {
            foreach (var n in options)
            {
                if (n is not JsonObject o) continue;
                o.Remove("score");
                // Keep the CardProbMod card-rating line as a floor reference even when the
                // advisor's own scores/notes are hidden. That sentence is stamped with a
                // leading marker so it can survive independently.
                var note = o["note"]?.GetValue<string>() ?? "";
                var kept = new List<string>();
                foreach (var part in note.Split(';'))
                {
                    var p = part.Trim();
                    if (p.StartsWith(CardRatingMarker, StringComparison.Ordinal))
                        kept.Add(p);
                }
                o["note"] = kept.Count > 0 ? string.Join("; ", kept) : null;
            }
        }
        if (suppress)
            payload.Remove("recommended");
        else
            payload["recommended"] = recommended;

        // If no combat solver is installed, say so plainly — otherwise the agent may waste a long
        // time watching a fight nobody is playing, assuming the solver is just thinking.
        try
        {
            var st = ReadLatestState();
            if (st != null && st["combatSolverAvailable"]?.GetValue<bool>() == false)
                payload["hint"] = "战斗没有求解器，出牌得你自己来（sts2_play_cards / sts2_end_turn）。";
        }
        catch { /* no state / old record: stay silent */ }

        return AgentToolResult.Ok(payload.ToJsonString(AgentJson.Options));
    }

    /// <summary>Take (and clear) the reconciliation snapshot for the conclusion just served.</summary>
    public static JsonObject? TakeReconciliation(JsonObject chooseArgs)
    {
        JsonObject? full;
        lock (Sync) { full = _pendingFull; _pendingFull = null; }
        if (full == null) return null;

        var opts = full["options"] as JsonArray;
        var rec = -1;
        try { rec = full["recommended"]?.GetValue<int>() ?? -1; } catch { }
        var choice = -1;
        try { choice = chooseArgs["choice"]?.GetValue<int>() ?? -1; } catch { }

        // Options carry an explicit "index" (game grid position). For most screens it equals the
        // array position, but route options are listed in RoutePolicy order while their index is
        // the (col,row) grid slot — so never index the array by rec/choice. Find by "index".
        JsonObject? ByIndex(int wanted)
        {
            if (opts == null || wanted < 0) return null;
            foreach (var n in opts)
                if (n is JsonObject o)
                {
                    var idx = -1;
                    try { idx = o["index"]?.GetValue<int>() ?? -1; } catch { }
                    if (idx == wanted) return o;
                }
            return null;
        }

        var recon = new JsonObject
        {
            ["recommended_index"] = rec,
            ["yours_matches_recommended"] = choice == rec,
        };
        var recObj = ByIndex(rec);
        if (recObj != null)
            recon["recommended_label"] = recObj["label"]?.GetValue<string>() ?? "";
        var choiceObj = ByIndex(choice);
        if (choiceObj != null && recObj != null)
        {
            try
            {
                var yours = choiceObj["score"]?.GetValue<double>() ?? 0;
                var recScore = recObj["score"]?.GetValue<double>() ?? 0;
                recon["score_delta"] = yours - recScore;
            }
            catch { }
        }
        return recon;
    }

    public static AgentToolResult Ping()
    {
        var json = new JsonObject
        {
            ["name"] = "sts2-advisor-bridge",
            ["bridge_version"] = "1.0.0",
            ["allow_actions"] = AgentBridgeService.AllowActions,
            ["port"] = AgentBridgeService.Port,
            ["adv"] = true,
            ["decision_source"] = DecisionPath,
        };
        return AgentToolResult.Ok(json.ToJsonString(AgentJson.Options));
    }

    /// <summary>Returns one unconsumed recommendation. Repeating the same decision yields waiting:true.</summary>
    /// <summary>
    /// The advisor writes its conclusion to one global file that a different run can overwrite.
    /// Refuse a conclusion whose captured identity doesn't match the live game, so the agent never
    /// acts on another character's / another act's decision. Capture failures fail open.
    /// </summary>
    private static bool ConclusionMatchesRun(JsonObject? state, out string why)
    {
        why = "";
        if (state == null) return true;
        try
        {
            var snap = MainThread.Invoke(() => AgentSnapshotBuilder.Capture());
            var run = snap.Json["run"] as JsonObject;
            var stChar = (state["character"]?.GetValue<string>() ?? "").ToUpperInvariant().Replace(" ", "");
            var liveChar = (run?["character_id"]?.GetValue<string>() ?? "").ToUpperInvariant();
            if (stChar.Length > 0 && liveChar.Length > 0 &&
                stChar != liveChar && !liveChar.StartsWith(stChar) && !stChar.StartsWith(liveChar))
            { why = "角色不符（结论 " + stChar + " / 当前 " + liveChar + "）"; return false; }
            var stAct = state["act"]?.GetValue<int>();
            var liveAct = run?["act"]?.GetValue<int>();
            if (stAct.HasValue && liveAct.HasValue && stAct != liveAct)
            { why = "幕不符（结论 " + stAct + " / 当前 " + liveAct + "）"; return false; }
            var stAsc = state["ascension"]?.GetValue<int>();
            var liveAsc = run?["ascension"]?.GetValue<int>();
            if (stAsc.HasValue && liveAsc.HasValue && stAsc != liveAsc)
            { why = "进阶不符（结论 " + stAsc + " / 当前 " + liveAsc + "）"; return false; }
            var stFloor = state["floor"]?.GetValue<int>();
            var liveFloor = run?["floor"]?.GetValue<int>();
            if (stFloor.HasValue && liveFloor.HasValue && Math.Abs(stFloor.Value - liveFloor.Value) > 1)
            { why = "楼层不符（结论 " + stFloor + " / 当前 " + liveFloor + "）"; return false; }
        }
        catch { return true; }
        return true;
    }

    public static AgentToolResult Next()
    {
        // Main menu / character select / lobby have no SpireStrategist decision yet. Serve the
        // vanilla menu options directly; adv_choose presses the same index through sts2_choose,
        // which AgentActions already routes to AgentMenuSupport.TryPress.
        if (TryMenu(out var menu))
            return menu;

        // The act map is the one screen SpireStrategist does not write to disk. Serve it first
        // (only while the map is open with travelable nodes), otherwise fall through to the file.
        if (TryRoute(out var route))
            return route;
        if (TrySelectionAdvice(out var selection))
            return selection;
        if (TryShopPreview(out var shop))
            return shop;

        JsonObject? decision;
        try
        {
            if (!File.Exists(DecisionPath))
                return AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"no_decision_file\"}");
            decision = JsonNode.Parse(File.ReadAllText(DecisionPath)) as JsonObject;
        }
        catch (Exception ex)
        {
            return AgentToolResult.Error($"adv_next: cannot read decision: {ex.Message}");
        }

        if (decision == null)
            return AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"empty_decision\"}");

        var id = decision["id"]?.GetValue<string>() ?? "";
        if (id.Length == 0)
            return AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"no_id\"}");

        var liveState = decision["state"] as JsonObject;
        if (!ConclusionMatchesRun(liveState, out var staleWhy))
            return AgentToolResult.Ok(new JsonObject
            {
                ["waiting"] = true,
                ["reason"] = "decision_stale",
                ["detail"] = "这不是当前局的推荐：" + staleWhy,
            }.ToJsonString(AgentJson.Options));

        lock (Sync)
        {
            if (id == _servedId)
                return AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"already_served\"}");
            _servedId = id;
        }

        var evaluation = decision["evaluation"] as JsonObject;
        var state = liveState;
        var kind = MapKind(decision["kind"]?.GetValue<string>() ?? "");
        var recommendedKey = evaluation?["recommendedKey"]?.GetValue<string>();

        // CardProbMod is a supplementary, archetype-agnostic win-rate table. Attach it to the
        // note on draft options so dsh has a second opinion to weigh. The primary recommendation
        // still comes from SpireStrategist, which understands the current run's archetype.
        var probTable = kind == "draft" ? ReadCardProb() : null;

        var options = new JsonArray();
        var optionList = decision["options"] as JsonArray;
        var scoreList = evaluation?["options"] as JsonArray;
        var scores = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (scoreList != null)
        {
            foreach (var node in scoreList)
                if (node is JsonObject s)
                    scores[s["key"]?.GetValue<string>() ?? ""] = s;
        }

        var recommended = -1;
        var index = 0;
        if (optionList != null)
        {
            foreach (var node in optionList)
            {
                if (node is not JsonObject option)
                    continue;
                var key = option["key"]?.GetValue<string>() ?? "";
                var label = option["name"]?.GetValue<string>() ?? key;
                scores.TryGetValue(key, out var score);
                var note = string.Join("; ", (score?["notes"] as JsonArray)?
                    .Select(n => n?.GetValue<string>() ?? "").Where(x => x.Length > 0)
                    ?? Array.Empty<string>());
                if (probTable != null && CardProbFor(label, probTable, out var prob))
                {
                    var extra = $"{CardRatingMarker}卡牌评分 {prob.Score:0}{prob.Rank} 胜率{prob.WinRate:0.#}%";
                    note = note.Length > 0 ? note + "; " + extra : extra;
                }

                options.Add(new JsonObject
                {
                    ["index"] = index,
                    ["label"] = label,
                    ["score"] = score?["score"]?.GetValue<double>(),
                    ["note"] = note,
                    ["key"] = key,
                });
                if (key == recommendedKey)
                    recommended = index;
                index++;
            }
        }

        // Neow / events can recommend Winged Boots highly; defer to a close alternative (m01940).
        recommended = AvoidFlightShoes(options, recommended);

        var result = new JsonObject
        {
            ["id"] = id,
            ["kind"] = kind,
            ["situation"] = Describe(state),
            ["options"] = options,
        };
        return Finish(result, options, recommended);
    }

    /// <summary>
    /// Route recommendations live only in SpireStrategist's in-memory RouteEvaluation, so reuse
    /// its own evaluator by reflection and align "col,row" nodes to AgentSnapshot's map index.
    /// Returns false whenever we are not on a travelable map, leaving the file-based path intact.
    /// </summary>
    private static bool TryRoute(out AgentToolResult result)
    {
        result = null!;
        try
        {
            Type? advisorType = null;
            Type? adapterType = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                advisorType ??= assembly.GetType("SpireStrategist.Mod.AdvisorService");
                adapterType ??= assembly.GetType("SpireStrategist.Mod.RouteAdapter");
                if (advisorType != null && adapterType != null)
                    break;
            }
            if (advisorType == null || adapterType == null)
                return false;

            var (evaluation, points) = MainThread.Invoke(() =>
            {
                var screen = NMapScreen.Instance;
                if (screen == null || !screen.IsOpen)
                    return ((object?)null, new List<NMapPoint>());

                var pts = AgentSnapshotBuilder.GetMapPoints(screen);
                if (pts.Count == 0)
                    return ((object?)null, pts);
                var currentProp = advisorType.GetProperty(
                    "Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var service = currentProp?.GetValue(null);
                if (service == null)
                    return ((object?)null, pts);
                var preview = adapterType.GetMethod(
                    "Preview", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (preview == null)
                    return ((object?)null, pts);
                return ((object?)preview.Invoke(null, new[] { service, (object)screen }), pts);
            });

            if (evaluation == null || points.Count == 0)
                return false;

            var byNode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < points.Count; i++)
            {
                var coord = points[i].Point.coord;
                byNode[$"{coord.col},{coord.row}"] = i;
            }

            var et = evaluation.GetType();
            var recommendedNode = et.GetProperty("RecommendedNode")?.GetValue(evaluation) as string ?? "";
            if (et.GetProperty("Options")?.GetValue(evaluation) is not System.Collections.IEnumerable rawOptions)
                return false;

            var options = new JsonArray();
            var recommended = -1;
            var fingerprint = new StringBuilder();
            var aligned = 0;
            foreach (var raw in rawOptions)
            {
                if (raw == null)
                    continue;
                var ot = raw.GetType();
                var node = ot.GetProperty("Node")?.GetValue(raw) as string ?? "";
                var kind = ot.GetProperty("Kind")?.GetValue(raw) as string ?? "";
                double score = 0;
                try { score = Convert.ToDouble(ot.GetProperty("Score")?.GetValue(raw)); }
                catch { /* leave 0 */ }
                var reasons = ot.GetProperty("Reasons")?.GetValue(raw) as string[] ?? Array.Empty<string>();

                byNode.TryGetValue(node, out var index);
                if (byNode.ContainsKey(node))
                    aligned++;
                options.Add(new JsonObject
                {
                    ["index"] = index,
                    ["label"] = RouteLabel(kind, node),
                    ["score"] = score,
                    ["note"] = string.Join("; ", reasons.Where(x => x.Length > 0)),
                    ["key"] = node,
                });
                if (node.Length > 0 && node == recommendedNode)
                    recommended = index;
                fingerprint.Append(node).Append(':').Append(score.ToString("F2")).Append('|');
            }

            // A stale / fallback evaluation (e.g. mid-travel) won't line up with the live
            // travelable points; do not serve a route the player cannot actually pick.
            if (options.Count == 0 || aligned == 0)
                return false;

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.Append('#').Append(recommendedNode).ToString())));
            var id = "route-" + hash.Substring(0, 16).ToLowerInvariant();
            lock (Sync)
            {
                if (id == _servedId)
                {
                    result = AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"already_served\"}");
                    return true;
                }
                _servedId = id;
            }

            var payload = new JsonObject
            {
                ["id"] = id,
                ["kind"] = "route",
                ["situation"] = "地图选路 · " + Describe(ReadLatestState()),
                ["options"] = options,
            };
            result = Finish(payload, options, recommended);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deck upgrade / remove / enchant / transform advice is written only to the per-session jsonl
    /// as selection_advice, never to latest-decision.json. Its option keys index the advisor's own
    /// candidate list (the upgradable subset for a smith, the whole deck for a removal), which does
    /// NOT match the game's card_select grid (which lists every card, upgradeable or not).
    ///
    /// Aligning by name alone breaks on duplicates — five Strikes in a deck are five distinct
    /// options and five distinct grid slots, so a name lookup collides. Align by name AND
    /// occurrence: the Nth advice entry with a given name pairs with the Nth grid slot with that
    /// name, in both lists' own order.
    /// </summary>
    private static bool TrySelectionAdvice(out AgentToolResult result)
    {
        result = null!;
        AgentSnapshot snap;
        try { snap = MainThread.Invoke(() => AgentSnapshotBuilder.Capture()); }
        catch { return false; }
        if (snap.Phase != "card_select" || !snap.Actionable)
            return false;
        var grid = snap.Json["options"] as JsonArray;
        if (grid == null || grid.Count == 0)
            return false;

        // Grid slots per card name, in screen order. An already-upgraded "打击+" is a different
        // card and never a candidate for a plain "打击" advice.
        var slotsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var gridNames = new List<string>();
        for (var i = 0; i < grid.Count; i++)
        {
            var label = grid[i]?["label"]?.GetValue<string>() ?? "";
            var raw = label.Split('(')[0].Trim();
            var norm = raw.TrimEnd('+', '＋').Trim();
            gridNames.Add(raw);
            if (norm.Length == 0)
                continue;
            var upgraded = raw.EndsWith("+") || raw.EndsWith("＋");
            var key = upgraded ? norm + "+" : norm;
            if (!slotsByName.TryGetValue(key, out var list))
                slotsByName[key] = list = new List<int>();
            list.Add(i);
        }
        // Consume a grid slot once; a second advice entry with the same name takes the next slot.
        var usedSlots = new HashSet<int>();
        var nextSlotOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var dir = SessionDir;
            if (dir.Length == 0 || !Directory.Exists(dir))
                return false;
            var files = Directory.GetFiles(dir, "session-*.jsonl")
                .OrderByDescending(File.GetLastWriteTimeUtc).Take(3);
            foreach (var file in files)
            {
                var lines = File.ReadAllLines(file);
                var from = Math.Max(0, lines.Length - 60);
                for (var li = lines.Length - 1; li >= from; li--)
                {
                    JsonObject? rec;
                    try { rec = JsonNode.Parse(lines[li]) as JsonObject; } catch { continue; }
                    if (rec == null || rec["type"]?.GetValue<string>() != "selection_advice")
                        continue;
                    var payload = rec["payload"] as JsonObject;
                    var ev = payload?["evaluation"] as JsonObject;
                    var optList = ev?["options"] as JsonArray;
                    if (optList == null || optList.Count == 0)
                        continue;
                    var recKey = ev?["recommendedKey"]?.GetValue<string>() ?? "";
                    var runId = payload?["runId"]?.GetValue<string>() ?? "";
                    var screen = payload?["screen"]?.GetValue<string>() ?? "";

                    var options = new JsonArray();
                    var recommended = -1;
                    var fp = new StringBuilder().Append(runId).Append('#');
                    var aligned = 0;
                    foreach (var node in optList)
                    {
                        if (node is not JsonObject so)
                            continue;
                        var name = (so["name"]?.GetValue<string>() ?? "").Trim().TrimEnd('+', '＋').Trim();
                        double score = 0;
                        try { score = so["score"]?.GetValue<double>() ?? 0; } catch { }
                        var key = so["key"]?.GetValue<string>() ?? "";

                        // The advisor lists plain names; an upgraded card appears as "X+" in the grid
                        // and is a different card, so match the plain name to the plain slots.
                        if (!slotsByName.TryGetValue(name, out var slots) || slots.Count == 0)
                        {
                            aligned = -1;
                            break;
                        }
                        nextSlotOf.TryGetValue(name, out var used);
                        if (used >= slots.Count)
                        {
                            aligned = -1;
                            break;
                        }
                        var gidx = slots[used];
                        nextSlotOf[name] = used + 1;
                        if (!usedSlots.Add(gidx))
                        {
                            aligned = -1;
                            break;
                        }
                        aligned++;

                        var note = string.Join("; ", (so["notes"] as JsonArray)?
                            .Select(n => n?.GetValue<string>() ?? "").Where(x => x.Length > 0)
                            ?? Array.Empty<string>());
                        var label = gridNames.Count > gidx ? gridNames[gidx] : name;
                        if (IsJunkCard(name))
                            note = (note.Length > 0 ? note + "; " : "") + "基础牌，按你的偏好视为垃圾";
                        options.Add(new JsonObject
                        {
                            ["index"] = gidx,
                            ["label"] = label,
                            ["score"] = score,
                            ["note"] = note,
                            ["key"] = key,
                        });
                        fp.Append(name).Append('#').Append(gidx).Append(':').Append(score.ToString("F2")).Append('|');
                        if (key == recKey)
                            recommended = gidx;
                    }
                    if (aligned <= 0 || options.Count == 0 || recommended < 0)
                        continue;

                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fp.ToString())));
                    var id = "sel-" + hash.Substring(0, 16).ToLowerInvariant();
                    lock (Sync)
                    {
                        if (id == _servedId)
                        {
                            result = AgentToolResult.Ok(new JsonObject
                            {
                                ["waiting"] = true,
                                ["reason"] = "already_served",
                            }.ToJsonString(AgentJson.Options));
                            return true;
                        }
                        _servedId = id;
                    }
                    var selPayload = new JsonObject
                    {
                        ["id"] = id,
                        ["kind"] = SelectionKind(screen),
                        ["situation"] = SelectionSituation(screen) + " · " + Describe(ReadLatestState()),
                        ["options"] = options,
                    };
                    result = Finish(selPayload, options, recommended);
                    return true;
                }
            }
        }
        catch { return false; }
        return false;
    }

    /// <summary>
    /// SpireStrategist writes shop advice to shop_preview in the session jsonl, never to
    /// latest-decision.json. Its choice keys are opaque item ids (or "remove:N"), so align by
    /// name + kind against the live merchant shelf. All "remove" choices collapse to the single
    /// "card removal" service slot: clicking it opens card_select, which TrySelectionAdvice then
    /// serves the per-card removal advice for (one-shot purge, like the original game).
    /// </summary>
    private static bool TryShopPreview(out AgentToolResult result)
    {
        result = null!;
        AgentSnapshot snap;
        try { snap = MainThread.Invoke(() => AgentSnapshotBuilder.Capture()); }
        catch { return false; }
        if (snap.Phase != "shop" || !snap.Actionable)
            return false;
        var grid = snap.Json["options"] as JsonArray;
        if (grid == null || grid.Count == 0)
            return false;

        var shelf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // grid index -> stable MerchantEntry.Id. The id does not shift when a purchase removes
        // an entry from the stocked list, so the agent can buy repeatedly by id.
        // 购买后 index 前移，entry_id 不变。
        var entryIds = new Dictionary<int, long>();
        for (var i = 0; i < grid.Count; i++)
        {
            var label = (grid[i]?["label"]?.GetValue<string>() ?? "").Trim();
            if (label.Length == 0)
                continue;
            // ShopLabel appends " [N gold]" to every entry. Strip it before matching against
            // shop_preview names, which carry no price suffix.
            if (grid[i]?["entry_id"] is { } eidNode)
            {
                try { entryIds[i] = eidNode.GetValue<long>(); }
                catch { try { entryIds[i] = long.Parse(eidNode.GetValue<string>()); } catch { } }
            }
            var priceBracket = label.LastIndexOf(" [", StringComparison.Ordinal);
            var clean = priceBracket >= 0 ? label.Substring(0, priceBracket).Trim() : label;
            if (clean.StartsWith("card removal", StringComparison.OrdinalIgnoreCase))
            {
                shelf["remove"] = i;
                continue;
            }
            var sep = clean.IndexOf(':');
            if (sep < 0)
                continue;
            var kind = clean.Substring(0, sep).Trim().ToLowerInvariant();
            var name = clean.Substring(sep + 1).Trim().TrimEnd('+', '＋').Trim();
            if (kind.Length == 0 || name.Length == 0)
                continue;
            var k = kind + ":" + name;
            if (!shelf.ContainsKey(k))
                shelf[k] = i;
        }
        if (shelf.Count == 0)
            return false;

        try
        {
            var dir = SessionDir;
            if (dir.Length == 0 || !Directory.Exists(dir))
                return false;
            var files = Directory.GetFiles(dir, "session-*.jsonl")
                .OrderByDescending(File.GetLastWriteTimeUtc).Take(3);
            foreach (var file in files)
            {
                var lines = File.ReadAllLines(file);
                var from = Math.Max(0, lines.Length - 60);
                for (var li = lines.Length - 1; li >= from; li--)
                {
                    JsonObject? rec;
                    try { rec = JsonNode.Parse(lines[li]) as JsonObject; } catch { continue; }
                    if (rec == null || rec["type"]?.GetValue<string>() != "shop_preview")
                        continue;
                    var payload = rec["payload"] as JsonObject;
                    var plan = payload?["plan"] as JsonObject;
                    var choices = plan?["choices"] as JsonArray;
                    if (choices == null || choices.Count == 0)
                        continue;
                    var recChoice = plan?["recommendation"] as JsonObject;
                    var recKey = recChoice?["key"]?.GetValue<string>() ?? "";
                    var recKind = (recChoice?["kind"]?.GetValue<string>() ?? "").ToLowerInvariant();
                    var runId = payload?["runId"]?.GetValue<string>() ?? "";

                    var options = new JsonArray();
                    var seenSlot = new HashSet<int>();
                    var fp = new StringBuilder().Append(runId).Append('#');
                    var recommended = -1;
                    var aligned = 0;
                    foreach (var node in choices)
                    {
                        if (node is not JsonObject c)
                            continue;
                        var kind = (c["kind"]?.GetValue<string>() ?? "").ToLowerInvariant();
                        var name = (c["name"]?.GetValue<string>() ?? "").Trim().TrimEnd('+', '＋').Trim();
                        double score = 0;
                        try { score = c["score"]?.GetValue<double>() ?? 0; } catch { }
                        var key = c["key"]?.GetValue<string>() ?? "";
                        var lookup = kind == "remove" ? "remove" : kind + ":" + name;
                        if (!shelf.TryGetValue(lookup, out var gidx) || !seenSlot.Add(gidx))
                            continue;
                        aligned++;
                        var note = string.Join("; ", (c["reasons"] as JsonArray)?
                            .Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0)
                            ?? Array.Empty<string>());
                        if (IsJunkCard(name) && kind == "remove")
                            note = (note.Length > 0 ? note + "; " : "") + "基础牌，按你的偏好优先删除";
                        var price = c["price"];
                        if (price != null)
                            note = "价 " + price.ToJsonString(AgentJson.Options) + (note.Length > 0 ? "; " + note : "");
                        var shopOption = new JsonObject
                        {
                            ["index"] = gidx,
                            ["label"] = kind == "remove" ? "card removal" : kind + ": " + name,
                            ["score"] = score,
                            ["note"] = note,
                            ["key"] = key,
                        };
                        if (entryIds.TryGetValue(gidx, out var entryId))
                            shopOption["entry_id"] = entryId;
                        options.Add(shopOption);
                        fp.Append(lookup).Append(':').Append(score.ToString("F2")).Append('|');
                        // Every remove choice shares the one purge slot; whichever is the
                        // recommendation, that slot is the answer.
                        if (key == recKey || (recKind == "remove" && kind == "remove"))
                            recommended = gidx;
                    }
                    if (aligned <= 0 || options.Count == 0 || recommended < 0)
                        continue;

                    recommended = AvoidFlightShoes(options, recommended);
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fp.ToString())));
                    var id = "shop-" + hash.Substring(0, 16).ToLowerInvariant();
                    lock (Sync)
                    {
                        if (id == _servedId)
                        {
                            result = AgentToolResult.Ok(new JsonObject
                            {
                                ["waiting"] = true,
                                ["reason"] = "already_served",
                            }.ToJsonString(AgentJson.Options));
                            return true;
                        }
                        _servedId = id;
                    }
                    var shopPayload = new JsonObject
                    {
                        ["id"] = id,
                        ["kind"] = "shop",
                        ["situation"] = "商店 · " + Describe(ReadLatestState()) + " · 买入可传 entry_id（不随购买前移）；只传 index 的话买完必须重读",
                        ["options"] = options,
                    };
                    result = Finish(shopPayload, options, recommended);
                    return true;
                }
            }
        }
        catch { return false; }
        return false;
    }

    /// <summary>
    /// Winged Boots are awkward to use: when the advisor ranks them top but a different option
    /// is close behind, hand the choice to that alternative instead. If the boots lead by a lot,
    /// keep them — a big lead is worth taking.
    /// </summary>
    private static int AvoidFlightShoes(JsonArray options, int recommended)
    {
        if (recommended < 0 || recommended >= options.Count)
            return recommended;
        var rec = options[recommended] as JsonObject;
        var recLabel = rec?["label"]?.GetValue<string>() ?? "";
        if (!recLabel.Contains("羽翼之靴", StringComparison.Ordinal))
            return recommended;
        double recScore = 0;
        try { recScore = rec?["score"]?.GetValue<double>() ?? 0; } catch { }

        var best = -1;
        var bestScore = double.MinValue;
        for (var i = 0; i < options.Count; i++)
        {
            if (i == recommended)
                continue;
            var o = options[i] as JsonObject;
            var label = o?["label"]?.GetValue<string>() ?? "";
            if (label.Contains("羽翼之靴", StringComparison.Ordinal))
                continue;
            double s = 0;
            try { s = o?["score"]?.GetValue<double>() ?? 0; } catch { }
            if (s > bestScore)
            {
                bestScore = s;
                best = i;
            }
        }
        if (best < 0 || bestScore <= 0)
            return recommended;
        var threshold = recScore > 0 ? recScore * 0.65 : 0;
        if (bestScore >= threshold)
        {
            var note = rec?["note"]?.GetValue<string>() ?? "";
            if (rec != null)
                rec["note"] = note + "; 廿不优先选羽翼之靴（难用），已让位给相近选项";
            return best;
        }
        return recommended;
    }

    /// <summary>Basic cards the player treats as trash: never upgrade them, but do remove or transform them.</summary>
    private static bool IsJunkCard(string name) =>
        name.Equals("打击", StringComparison.OrdinalIgnoreCase)
        || name.Equals("防御", StringComparison.OrdinalIgnoreCase);

    private static string SelectionKind(string screen) => screen.ToLowerInvariant() switch
    {
        "ndeckupgradeselectscreen" => "upgrade",
        "ndeckcardselectscreen" => "remove",
        "ndecktransformselectscreen" => "transform",
        "ndeckenchantselectscreen" => "enchant",
        _ => "draft",
    };

    private static string SelectionSituation(string screen) => screen.ToLowerInvariant() switch
    {
        "ndeckupgradeselectscreen" => "锻造：选一张牌升级",
        "ndeckcardselectscreen" => "删牌：选一张牌从牌组移除",
        "ndecktransformselectscreen" => "变化：选一张牌发生变化",
        "ndeckenchantselectscreen" => "附魔：选一张牌附魔",
        _ => "选牌",
    };

    private static JsonObject? ReadLatestState()
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(DecisionPath) ?? "", "latest-state.json");
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch { return null; }
    }

    private static string RouteLabel(string kind, string node) => kind.ToLowerInvariant() switch
    {
        "monster" => "战斗",
        "elite" => "精英",
        "rest" => "营火",
        "shop" => "商店",
        "event" => "事件",
        "treasure" => "宝箱",
        "boss" => "Boss",
        _ => kind.Length > 0 ? kind : "节点",
    } + $" ({node})";

    /// <summary>
    /// Resolves dsh's pick (by index) to a game action. Draft keys map straight to the card index;
    /// the skip alternative uses sts2_choose's skip; everything else falls back to the option index,
    /// which the advisor and the game enumerate in the same order. Route keys are "col,row"; they
    /// use that same aligned index.
    /// </summary>
    public static (string Tool, JsonObject Args) ResolveChoice(JsonObject args)
    {
        var choice = -1;
        try { choice = args["choice"]?.GetValue<int>() ?? -1; }
        catch { try { choice = int.TryParse(args["choice"]?.GetValue<string>(), out var v) ? v : -1; } catch { } }

        var decisionId = "";
        try { decisionId = args["id"]?.GetValue<string>() ?? ""; } catch { }

        long? shopEntryId = null;

        // In-memory conclusions (menu / route / selection / shop) do not live in latest-decision.json;
        // their index is already aligned to the live screen, so press it straight through. Only a
        // real journal decision needs its key translated (card:N -> draw index, alternative -> skip).
        var inMemory = decisionId.StartsWith("menu-", StringComparison.OrdinalIgnoreCase)
            || decisionId.StartsWith("route-", StringComparison.OrdinalIgnoreCase)
            || decisionId.StartsWith("sel-", StringComparison.OrdinalIgnoreCase)
            || decisionId.StartsWith("shop-", StringComparison.OrdinalIgnoreCase);

        var key = "";
        // Prefer the conclusion we just served: its options carry the exact key (card:N,
        // alternative:0, ...) and its id is what adv_choose echoes back. Re-reading
        // latest-decision.json is fragile — mechanical sweeps can advance it before the pick
        // lands, the id stops matching, and "skip" silently degrades to a raw index (which
        // reopens the card reward and loops). {index} is already aligned for in-memory kinds.
        JsonObject? pending;
        lock (Sync) pending = _pendingFull;

        // A shop purchase can carry a stable entry_id. Read it from the conclusion we served:
        // buying renumbers every index behind the sold entry, so replaying an index across two
        // purchases buys the wrong slot. 商店买过一次后 index 会整体前移，entry_id 不会。
        if (inMemory && pending != null && choice >= 0)
        {
            var shopId = pending["id"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(decisionId) || decisionId == shopId)
            {
                var sOpts = pending["options"] as JsonArray;
                if (sOpts != null && choice < sOpts.Count && sOpts[choice] is JsonObject so
                    && so["entry_id"] is { } eid)
                {
                    try { shopEntryId = eid.GetValue<long>(); }
                    catch { try { shopEntryId = long.TryParse(eid.GetValue<string>(), out var v) ? v : null; } catch { } }
                }
            }
        }

        if (!inMemory && pending != null)
        {
            var pid = pending["id"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(decisionId) || decisionId == pid)
            {
                var pOpts = pending["options"] as JsonArray;
                if (pOpts != null && choice >= 0 && choice < pOpts.Count && pOpts[choice] is JsonObject po)
                    key = po["key"]?.GetValue<string>() ?? "";
            }
        }
        if (key.Length == 0)
        {
            try
            {
                if (!inMemory && File.Exists(DecisionPath)
                    && JsonNode.Parse(File.ReadAllText(DecisionPath)) is JsonObject d)
                {
                    var id = args["id"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(id) || id == d["id"]?.GetValue<string>())
                    {
                        var list = d["options"] as JsonArray;
                        if (list != null && choice >= 0 && choice < list.Count && list[choice] is JsonObject o)
                            key = o["key"]?.GetValue<string>() ?? "";
                    }
                }
            }
            catch { /* fall back to the raw index */ }
        }

        var actionArgs = new JsonObject();
        if (shopEntryId is { } sid)
            actionArgs["entry_id"] = sid;
        if (key.StartsWith("card:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.Substring(5), out var cardIndex))
        {
            actionArgs["index"] = cardIndex;
        }
        else if (key.StartsWith("alternative:", StringComparison.OrdinalIgnoreCase))
        {
            actionArgs["skip"] = true;
        }
        else
        {
            actionArgs["index"] = choice;
        }
        return ("sts2_choose", actionArgs);
    }

    private static string MapKind(string raw) => raw.ToLowerInvariant() switch
    {
        "cards" or "card" or "upgrade" => "draft",
        "map" or "route" => "route",
        "event" => "event",
        "combat" => "combat",
        "rest" or "shop" or "reward" or "relic" or "treasure" => "reward",
        _ => string.IsNullOrEmpty(raw) ? "decision" : raw,
    };

    private static string Describe(JsonObject? state)
    {
        if (state == null) return "";
        string Get(string k) { try { return state[k]?.GetValue<string>() ?? ""; } catch { return ""; } }
        double Num(string k) { try { return state[k]?.GetValue<double>() ?? 0; } catch { return 0; } }
        var parts = new List<string>();
        var character = Get("character");
        if (character.Length > 0) parts.Add(character);
        var asc = Num("ascension");
        if (asc > 0) parts.Add("A" + asc.ToString("0"));
        var floor = Num("floor");
        if (floor > 0) parts.Add("F" + floor.ToString("0"));
        var hp = Num("hp"); var maxHp = Num("maxHp");
        if (maxHp > 0) parts.Add($"HP {hp:0}/{maxHp:0}");
        var gold = Num("gold");
        if (gold > 0) parts.Add("gold " + gold.ToString("0"));
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Main menu / character select / lobbies are not in-game decisions, so SpireStrategist has no
    /// journal entry for them. Expose the vanilla menu options as an advisor conclusion so dsh can
    /// pick a character / ascension / run mode before the tower run starts. adv_choose presses the
    /// same index through sts2_choose, which AgentActions already routes to AgentMenuSupport.TryPress.
    /// No recommended pick: these are identity/ascension choices for dsh to make.
    /// </summary>
    private static bool TryMenu(out AgentToolResult result)
    {
        result = null!;
        try
        {
            var capture = MainThread.Invoke(() =>
                AgentMenuSupport.TryCapture(out var c) ? c : null);
            if (capture == null || !capture.Actionable || capture.Options.Count == 0)
                return false;

            var phase = capture.Phase.ToLowerInvariant();
            if (phase is not ("menu" or "char_select" or "daily_lobby" or "custom_lobby"
                or "dread_lobby" or "blitz_lobby"))
                return false;

            var options = new JsonArray();
            var fingerprint = new StringBuilder();
            foreach (var o in capture.Options)
            {
                if (o == null) continue;
                var note = o.Kind;
                if (o.Ticked) note += " ✓";
                if (!o.Enabled) note += " (不可用)";
                options.Add(new JsonObject
                {
                    ["index"] = o.Index,
                    ["label"] = o.Label,
                    ["score"] = null,
                    ["note"] = note,
                    ["key"] = o.Id,
                });
                fingerprint.Append(o.Index).Append(':').Append(o.Label).Append('|');
            }
            if (options.Count == 0) return false;

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.Append('#').Append(phase).ToString())));
            var id = "menu-" + hash.Substring(0, 16).ToLowerInvariant();
            lock (Sync)
            {
                if (id == _servedId)
                {
                    result = AgentToolResult.Ok("{\"waiting\":true,\"reason\":\"already_served\"}");
                    return true;
                }
                _servedId = id;
            }

            var payload = new JsonObject
            {
                ["id"] = id,
                ["kind"] = "menu",
                ["situation"] = "开局 · " + (capture.Title.Length > 0 ? capture.Title : phase),
                ["options"] = options,
                ["recommended"] = -1,
            };
            result = AgentToolResult.Ok(payload.ToJsonString(AgentJson.Options));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
