import assert from 'node:assert/strict'
import net from 'node:net'
import test from 'node:test'
import { Bridge, BridgeError } from '../lib/bridge.js'

/** A minimal fake game-side bridge that records calls and replies via `handler`. */
function startFakeBridge(handler) {
  const requests = []
  const server = net.createServer((socket) => {
    let buffer = ''
    socket.on('data', (chunk) => {
      buffer += chunk.toString('utf8')
      let newline
      while ((newline = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, newline).trim()
        buffer = buffer.slice(newline + 1)
        if (!line) continue
        const request = JSON.parse(line)
        requests.push(request)
        handler(request, socket)
      }
    })
  })
  return new Promise((resolve) => {
    server.listen(0, '127.0.0.1', () => {
      resolve({
        port: server.address().port,
        requests,
        close: () => new Promise((done) => server.close(done)),
      })
    })
  })
}

function reply(socket, payload) {
  socket.write(JSON.stringify(payload) + '\n')
}

test('adv_next conclusion is delivered verbatim as text', async () => {
  const conclusion = JSON.stringify({
    id: 'rec-1',
    kind: 'draft',
    situation: '第 2 层，血 48/70，即将进精英房',
    options: [
      { index: 0, label: '闪电连击', score: 8.4, note: '清杂兵快' },
      { index: 1, label: '铁壁', score: 6.1, note: '精英战稳但慢' },
    ],
    recommended: 0,
  })
  const fake = await startFakeBridge((request, socket) => {
    reply(socket, { id: request.id, ok: true, result: { text: conclusion } })
  })
  try {
    const bridge = new Bridge({ port: fake.port, connectTimeoutMs: 1000 })
    const result = await bridge.call('adv_next', { timeout_seconds: 25 })
    assert.equal(result.text, conclusion)
    assert.deepEqual(fake.requests[0], {
      id: 1,
      call: 'adv_next',
      args: { timeout_seconds: 25 },
    })
    bridge.dispose()
  } finally {
    await fake.close()
  }
})

test('adv_choose forwards the chosen index and recommendation id', async () => {
  const fake = await startFakeBridge((request, socket) => {
    reply(socket, { id: request.id, ok: true, result: { text: 'accepted' } })
  })
  try {
    const bridge = new Bridge({ port: fake.port, token: 'secret', connectTimeoutMs: 1000 })
    const result = await bridge.call('adv_choose', { id: 'rec-1', choice: 1 })
    assert.equal(result.text, 'accepted')
    assert.equal(fake.requests[0].token, 'secret')
    assert.deepEqual(fake.requests[0].args, { id: 'rec-1', choice: 1 })
    bridge.dispose()
  } finally {
    await fake.close()
  }
})

test('adv_ping unreachable surfaces BridgeError', async () => {
  const bridge = new Bridge({ port: 1, connectTimeoutMs: 500 })
  await assert.rejects(() => bridge.call('adv_ping', {}), (error) => {
    assert.ok(error instanceof BridgeError)
    return true
  })
  bridge.dispose()
})

test('handles fragmented and batched response lines', async () => {
  const fake = await startFakeBridge((request, socket) => {
    if (request.call === 'first') {
      const line = JSON.stringify({ id: 1, ok: true, result: { text: 'one' } }) + '\n'
      const second = JSON.stringify({ id: 2, ok: true, result: { text: 'two' } }) + '\n'
      socket.write(line.slice(0, 7))
      setTimeout(() => socket.write(line.slice(7) + second), 10)
    }
  })
  try {
    const bridge = new Bridge({ port: fake.port, connectTimeoutMs: 1000 })
    const first = bridge.call('first', {})
    const second = bridge.call('second', {})
    assert.equal((await first).text, 'one')
    assert.equal((await second).text, 'two')
    bridge.dispose()
  } finally {
    await fake.close()
  }
})
