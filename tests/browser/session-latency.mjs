// Paired browser smoke on two disposable, local, simulated releases. Only emit aggregate times.
import assert from 'node:assert/strict'
import { createHash, X509Certificate } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { chromium } from 'playwright'
import { browserOptions, signInWithIdentity, simulationOrigin } from './identity-sign-in.mjs'

const oldOrigin = 'https://localhost:15187'
const baselinePin = createHash('sha256')
  .update(new X509Certificate(readFileSync(process.env.MB_BASELINE_CERT)).publicKey.export({type:'spki', format:'der'}))
  .digest('base64')
const baselineOptions = {
  executablePath: process.env.MB_CHROMIUM,
  args: ['--ignore-certificate-errors-spki-list=' + baselinePin],
}

async function measure(page, count) {
  return page.evaluate(async n => {
    const times = []
    for (let i = 0; i < n; i++) {
      const start = performance.now()
      const result = await fetch('/v1/session', {cache:'no-store', redirect:'error'})
      if (result.status !== 200 || !(await result.json()).simulation) throw Error('Expected simulated session')
      times.push(performance.now() - start)
    }
    times.sort((a, b) => a - b)
    return [0.5, 0.95, 0.99].map(p => times[Math.ceil(n * p) - 1])
  }, count)
}

const browser = await chromium.launch(browserOptions())
let baseline
try {
  baseline = await chromium.launch(baselineOptions)
  const old = await baseline.newPage()
  await old.goto(oldOrigin + '/templates')
  await old.getByLabel('Account').fill('local-admin')
  await old.keyboard.press('Tab')
  assert.equal(new URL(old.url()).origin, oldOrigin)
  assert.equal(await old.locator('input[type=password]:focus').count(), 1)
  await old.keyboard.insertText(readFileSync(process.env.MB_BASELINE_PASSWORD_FILE, 'utf8').trim())
  await old.keyboard.press('Enter')
  await old.waitForSelector('[data-id]')

  const next = await browser.newPage()
  const origin = simulationOrigin()
  await next.goto(origin.href + 'templates')
  await signInWithIdentity(next, origin)
  await next.waitForSelector('[data-id]')
  for (let run = 0; run <= 6; run++) {
    const pair = [['main', old], ['candidate', next]]
    if (run && run % 2 === 0) pair.reverse()
    for (const [label, page] of pair) {
      const [p50, p95, p99] = await measure(page, run ? 1500 : 100)
      if (run) console.log(JSON.stringify({run, label, p50, p95, p99}, (_, x) =>
        typeof x === 'number' ? +x.toFixed(2) : x))
    }
  }
} finally {
  await baseline?.close()
  await browser.close()
}
