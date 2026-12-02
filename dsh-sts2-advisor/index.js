/**
 * dsh-sts2-advisor — 廿的杀戮尖塔2「只看结论」插件。
 *
 * 分工：本地 mod 负责读盘面、算抓牌/路线推荐、自动出牌；本插件只把
 * mod 算好的结论喂给 agent（adv_next），agent 做取舍后用一个索引回传
 * （adv_choose）。agent 不读原始盘面、不逐张推理、不出牌。
 *
 * 传输沿用 dsh-sts2 的桥：127.0.0.1 TCP，行分隔 JSON，UTF-8。
 *   → {"id":1,"token":"optional","call":"adv_next","args":{}}
 *   ← {"id":1,"ok":true,"result":{"text":"{...recommendation json...}"}}
 */

import { defineTool } from '@deepseek-ai/dsh-tools'
import { Bridge } from './lib/bridge.js'

let Schema = null
try {
  const schemastery = await import('@deepseek-ai/schemastery')
  Schema = schemastery.default ?? schemastery.Schema ?? null
} catch {
  Schema = null
}

export const name = 'sts2-advisor'
export const inject = ['tools']

const DEFAULT_CONFIG = {
  host: '127.0.0.1',
  port: 26333,
  token: '',
  requestTimeoutMs: 60000,
}

function volatileField(schema) {
  if (typeof schema.volatile === 'function') return schema.volatile()
  schema.meta = { ...(schema.meta ?? {}), volatile: true }
  return schema
}

export const Config =
  Schema === null
    ? undefined
    : Schema.object({
        host: volatileField(Schema.string().default(DEFAULT_CONFIG.host)),
        port: volatileField(Schema.number().default(DEFAULT_CONFIG.port)),
        token: volatileField(Schema.string().default(DEFAULT_CONFIG.token)),
        requestTimeoutMs: Schema.number().default(DEFAULT_CONFIG.requestTimeoutMs),
      })

function readConfigValue(value, fallback) {
  if (value !== null && typeof value === 'object' && typeof value.get === 'function') {
    try {
      const live = value.get()
      return live === undefined ? fallback : live
    } catch {
      return fallback
    }
  }
  return value === undefined ? fallback : value
}

export function normalizeConfig(config) {
  const read = (key) => readConfigValue(config?.[key], DEFAULT_CONFIG[key])
  const port = Number(read('port'))
  const timeout = Number(read('requestTimeoutMs'))
  return {
    host: String(read('host') || DEFAULT_CONFIG.host),
    port: Number.isInteger(port) && port > 0 && port <= 65535 ? port : DEFAULT_CONFIG.port,
    token: String(read('token') ?? ''),
    requestTimeoutMs: Number.isFinite(timeout)
      ? Math.min(Math.max(timeout, 1000), 120000)
      : DEFAULT_CONFIG.requestTimeoutMs,
  }
}

/** Proxy a call straight to the game-side bridge and return its text. */
function bridgeTool(name, description, parameters, options = {}) {
  return defineTool({
    name,
    description,
    parameters,
    output: {
      schema: { type: 'string' },
      render: (_args, value) => [{ type: 'text', text: value }],
    },
    timeoutMs: options.timeoutMs ?? 60000,
    async execute(args, exec) {
      const result = await options.bridge.call(name, args ?? {}, {
        signal: exec.signal,
        timeoutMs: options.timeoutMs ?? 60000,
      })
      return result.text ?? ''
    },
  })
}

export function apply(ctx, rawConfig) {
  const config = normalizeConfig(rawConfig)
  const bridge = new Bridge(config)
  const logger = ctx.logger?.('sts2-advisor')
  logger?.info?.(`dsh-sts2-advisor loaded; advisor bridge ${config.host}:${config.port}`)

  function liveConfig() {
    try {
      return ctx.fiber?.config ?? rawConfig
    } catch {
      return rawConfig
    }
  }

  function syncEndpoint() {
    const next = normalizeConfig(liveConfig())
    if (
      next.host === bridge.host &&
      next.port === bridge.port &&
      next.token === bridge.token
    ) return false
    bridge.host = next.host
    bridge.port = next.port
    bridge.token = next.token
    bridge.requestTimeoutMs = next.requestTimeoutMs
    try { bridge.dispose() } catch { /* already gone */ }
    return true
  }

  // Volatile endpoint fields can change live from the plugin settings card.
  try {
    ctx.on?.('fiber/update', syncEndpoint)
  } catch { /* older hosts have no such event */ }

  async function connectionReport(signal, timeoutMs = 5000) {
    syncEndpoint()
    const target = `${bridge.host}:${bridge.port}`
    try {
      const result = await bridge.call('adv_ping', {}, { signal, timeoutMs })
      const text = result.text ?? ''
      return `CONNECTED at ${target}.\n${text || 'Game-side advisor bridge is reachable.'}`
    } catch (error) {
      return [
        `NOT CONNECTED at ${target}.`,
        error?.message ?? String(error),
        '',
        'Checklist:',
        '  1. Slay the Spire 2 is running.',
        '  2. The advisor bridge mod is installed and enabled.',
        '  3. bridge host/port match the game-side mod settings.',
        '  4. The token matches, if one is set on either side.',
      ].join('\n')
    }
  }

  ctx.tools.register(defineTool({
    name: 'adv_status',
    description:
      'Check whether dsh is connected to the game-side advisor bridge. Call this first, or when ' +
      'the player asks whether the game is connected. Returns CONNECTED / NOT CONNECTED. ' +
      'HOW TO PLAY: prefer these four adv_* tools. Each adv_* call bundles the locally-computed ' +
      'conclusion AND auto-sweeps every mechanical step (claiming gold/potions/card rewards, ' +
      'opening the card-reward screen, pressing continue, opening/looting chests, opening the ' +
      'shop shelf, leaving rooms, advancing the win screen) — the steps taken are listed in the ' +
      '"swept" field; combat is auto-played by the in-game solver. So the efficient loop is: ' +
      'adv_next to read a conclusion, pick one option yourself, adv_choose to send it back. ' +
      'The lower-level sts2_* tools are also available when you want direct control — ' +
      'sts2_choose (pick a numbered option), sts2_state (raw snapshot), sts2_proceed (advance), ' +
      'sts2_play_cards / sts2_end_turn (fight manually), sts2_decide, sts2_claim_rewards, etc. ' +
      'They work, but they are less efficient: no bundled conclusion and no auto-sweep, so you ' +
      'must drive each beat yourself. Prefer adv_* for the normal loop; reach for a raw sts2_* ' +
      'tool only when you specifically need the fine control.',
    parameters: {},
    output: {
      schema: { type: 'string' },
      render: (_args, value) => [{ type: 'text', text: value }],
    },
    timeoutMs: 20000,
    async execute(_args, exec) {
      return await connectionReport(exec.signal, 5000)
    },
  }))

  ctx.tools.register(bridgeTool(
    'adv_next',
    'Wait for the next locally-computed recommendation from the game-side mod. ' +
    'Returns a compact conclusion only — situation summary, candidate options with scores and notes. ' +
    'Read them, choose one option yourself, then call adv_choose. ' +
    'Combat fights are played automatically by the in-game solver and are FAST: most finish ' +
    'within ~5s, hard ones ~5-15s, never above 30s. While a fight runs this returns ' +
    '{waiting:true,reason:"already_served"}. When you see that, just poll again with a SHORT ' +
    'timeout_seconds (15 is enough) — never sleep or wait a long time; the next real decision ' +
    'appears the moment the fight ends. Bound with timeout_seconds; returns {waiting:true} on timeout. ' +
    'Mechanical steps were already swept before this conclusion — see the "swept" field, so you ' +
    'rarely need to redo them by hand. A bare {"waiting":true} with no reason means the ' +
    'conclusion was already served (same id); poll again at the next decision. ' +
    'Shop conclusions also carry entry_id and detail: detail is what the item actually does ' +
    '(relic/potion effect text, card text) so you can judge value, not just price; entry_id is ' +
    'stable across purchases while options[].index shifts every time you buy something. ' +
    'If you want fine control instead, the low-level sts2_* tools are available too (see adv_status).',
    {
      timeout_seconds: {
        type: 'integer',
        description: 'How long to wait for a recommendation (1-55, default 25; use 15 while a fight is auto-resolving).',
      },
    },
    { bridge, timeoutMs: 60000 },
  ))

  ctx.tools.register(bridgeTool(
    'adv_choose',
    'Send your single choice back to the game-side mod: pick the option index you want from the ' +
    'last adv_next conclusion. The mod executes it (including automatic card play). ' +
    'Pass the recommendation id to avoid acting on a stale conclusion. The reply tells you ' +
    'which option the mod would have picked and how many points your choice differed by. ' +
    'One adv_choose is all you send — the mod then auto-sweeps follow-up screens and the reply ' +
    'lists them in "swept". If the reply says phase=combat or a "继续"/map beat, just call ' +
    'adv_next again; the next decision will be served there. For fine control you may use the ' +
    'low-level sts2_* tools (sts2_choose / sts2_proceed / sts2_play_cards / ...) instead, but ' +
    'adv_choose is the efficient path because it bundles the auto-sweep.',
    {
      id: { type: 'string', description: 'The id from the adv_next recommendation.' },
      choice: {
        type: 'integer',
        description: 'The index of the chosen option (from options[].index), or the recommended one.',
      },
      entry_id: {
        type: 'integer',
        description:
          'Shop only: the stable options[].entry_id of the item to buy. Prefer this over choice ' +
          'when buying more than one item — after each purchase every index behind the sold slot ' +
          'shifts by one, so a re-used index buys the wrong item. entry_id never shifts.',
      },
    },
    { bridge, timeoutMs: 20000 },
  ))

  ctx.tools.register(bridgeTool(
    'adv_note',
    'Save a short note about this run to the game-side mod (deck plan, boss plan, a route goal). ' +
    'Persists on the mod side and can be surfaced in later recommendations.',
    {
      text: { type: 'string', required: true, description: 'Note text, at most 300 characters.' },
    },
    { bridge, timeoutMs: 15000 },
  ))

  ctx.on?.('dispose', () => {
    try { bridge.dispose() } catch { /* already gone */ }
  })
}
