// Local simulation only. No customer sends or provider management calls.
import { strict as assert } from 'node:assert'
import { randomBytes } from 'node:crypto'
import { chromium } from 'playwright'

const origin = new URL(process.env.MB_TEST_ORIGIN || 'https://localhost:5187')
assert.equal(origin.protocol, 'https:')
assert.ok(['127.0.0.1', 'localhost'].includes(origin.hostname))
const account = process.env.MB_TEST_OPERATOR
const password = process.env.MB_TEST_PASSWORD
assert.ok(account && password, 'Configure an operator on the isolated test database')
const key = 'browser_' + [...randomBytes(10)].map((n) => String.fromCharCode(97 + (n % 26))).join('')
const browser = await chromium.launch({ executablePath: process.env.MB_CHROMIUM })
const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 320, height: 720 } })
const p = await context.newPage()
const button = (name) => p.getByRole('button', { name, exact: true })
const errors = []
p.on('console', message => {
  if (message.type() === 'error' && !message.text().startsWith('Failed to load resource:')) errors.push(message.text())
})
p.on('pageerror', (e) => errors.push(e.name))
p.setDefaultTimeout(15000)
async function confirm(name) {
  await p.locator('dialog').getByRole('button', { name, exact: true }).click()
}
async function change(apps, action) {
  for (const app of apps)
    await p.locator('[name=app]').locator('..').filter({ hasText: app }).locator('input').check()
  await p.locator('#reason').fill('Synthetic browser verification')
  await button(action + ' selected').click()
  await confirm(action)
  await p.getByText('Access changes saved.').waitFor()
}
try {
  await p.clock.install()
  await p.goto(new URL('/templates', origin).href)
  await p.getByLabel('Account').fill(account)
  await p.keyboard.press('Tab')
  await p.keyboard.type(password)
  await p.keyboard.press('Enter')
  await p.waitForSelector('[data-id]')
  assert.equal(
    (await context.request.get(new URL('/v1/session', origin).href).then((r) => r.json())).simulation,
    true,
  )
  assert.equal(await p.evaluate(() => document.body.scrollWidth), 320)
  await button('Import from Meta').click()
  await p.getByLabel('Provider name').fill('sample_receipt')
  await p.route(
    '**/v1/provider-templates?*',
    (route) =>
      route.fulfill({ status: 502, json: { error: 'Meta inventory is unavailable. Retry the lookup.' } }),
    { times: 1 },
  )
  await button('Search inventory').click()
  await p.getByText(/Meta inventory is unavailable/).waitFor()
  assert.equal(await p.getByLabel('Provider name').inputValue(), 'sample_receipt')
  await button('Search inventory').click()
  await p.locator('[data-pick]').click()
  await p.locator('#purpose').fill('Keep this unsaved purpose')
  await p.route(
    '**/v1/template-imports',
    (route) => route.fulfill({ status: 422, json: { error: 'Meta refused the request (HTTP 403)' } }),
    { times: 1 },
  )
  await button('Import mapping').click()
  await p.getByText(/Meta refused the request/).waitFor()
  assert.equal(await p.locator('#purpose').inputValue(), 'Keep this unsaved purpose')
  await p.locator('#back').click()
  await confirm('Discard')
  await p.locator('#new').click()
  await p.locator('#key').fill(key)
  await p.locator('#name').focus()
  await p.clock.fastForward(16000)
  const activity = p.waitForResponse((r) => r.url().endsWith('/v1/session/activity'))
  await p.keyboard.type('Browser payment')
  const touch = await activity
  assert.equal(touch.status(), 204)
  assert.equal(touch.request().postData(), null)
  assert.equal(await p.locator('#key').inputValue(), key)
  await p.route('**/v1/session/activity', (route) => route.fulfill({ status: 503 }), { times: 1 })
  await p.clock.fastForward(16000)
  await p.keyboard.type(' ')
  await p.getByText(/Activity could not be confirmed/).waitFor()
  assert.equal(await p.evaluate(() => document.activeElement.id), 'name')
  await p.keyboard.type('receipt')
  assert.equal(await p.locator('#name').inputValue(), 'Browser payment receipt')
  await p.clock.fastForward(16000)
  await p.keyboard.press('Tab')
  await p.locator('#activity-notice').waitFor({ state: 'hidden' })
  await p.locator('#purpose').fill('A payment for the named merchant')
  await button('Next').click()
  await p.locator('#body').fill('Sankrav · {{merchant}} received payment. Total after discount is final.')
  await p.locator('#bodyFields [name=example]').fill('Demo Store')
  await button('Jump to preview ↓').click()
  assert.match(await p.locator('.bubble').innerText(), /Demo Store received payment\. Total after discount is final\./)
  await button('Sign out').click()
  await confirm('Stay')
  assert.equal(await p.locator('#key').inputValue(), key)
  await button('Next').click()
  await button('Next').click()
  await button('Save draft').click()
  await p.getByText(/Draft saved/).waitFor()
  const revisionPath = '/v1/template-revisions/' + new URL(p.url()).searchParams.get('revision')
  for (const evidence of ['(HTTP 429)', '(HTTP 400) code 80007']) {
    await p.route(
      '**' + revisionPath,
      async (route) => {
        const response = await route.fetch()
        const data = await response.json()
        data.revision.status = 'Submitting'
        data.operation = {
          id: 'fixture',
          kind: 'Create',
          state: 'RateLimited',
          error: `Meta rate limit reached ${evidence}. Submission will retry automatically.`,
          due: new Date(Date.now() + 600000).toISOString(),
        }
        await route.fulfill({ response, json: data })
      },
      { times: 1 },
    )
    await p.reload()
    await p.getByText(/Next retry/).waitFor()
    assert.ok((await p.locator('#review').innerText()).includes(evidence))
    assert.equal(await p.locator('#submit').count(), 0)
    assert.equal(await p.locator('#sync').isDisabled(), true)
  }
  await p.route(
    '**' + revisionPath,
    async (route) => {
      const response = await route.fetch()
      const data = await response.json()
      const reason = 'Meta refused the request (HTTP 400) code 100'
      Object.assign(data.revision, { status: 'Rejected', reason })
      data.operation = { id: 'fixture', kind: 'Create', state: 'Done', error: reason }
      await route.fulfill({ response, json: data })
    },
    { times: 1 },
  )
  await p.reload()
  await p.getByText(/HTTP 400/).waitFor()
  assert.equal(await p.locator('#sync, #submit').count(), 0)
  await button('Create corrected revision').click()
  await p.locator('#save').waitFor()
  assert.equal(await p.locator('#key').inputValue(), key)
  assert.equal(await p.locator('#key').isDisabled(), true)
  await p.goto(new URL('/templates?revision=' + revisionPath.split('/').pop(), origin).href)
  await button('Submit for review').click()
  await confirm('Submit')
  await p.waitForSelector('#publish:enabled')
  await change(['retail', 'garage'], 'Publish')
  await p.setViewportSize({ width: 1280, height: 850 })
  await change(['garage'], 'Withdraw')
  await p.locator('#back').click()
  await p.locator('[name=search]').fill(key)
  await button('Apply filters').click()
  await p.waitForFunction(() => document.querySelectorAll('tbody tr').length === 1)
  const row = await p.locator('tbody tr').innerText()
  assert.ok(row.includes('retail v1') && !row.includes('garage v1'))
  await p.locator('[data-id]').click()
  await p.locator('#reason').fill('End of local exercise')
  await button('Retire revision').click()
  await confirm('Retire')
  await p.getByText('Access changes saved.').waitFor()
  const other = await context.newPage()
  await other.goto(p.url())
  await other.locator('#preview').waitFor()
  await p.route('**/auth/sign-out', route => route.fulfill({ status: 503 }), { times: 1 })
  await button('Sign out').click()
  await confirm('Sign out')
  await button('Retry sign-out').click()
  await p.locator('[name=account]').waitFor()
  await other.locator('[name=account]').waitFor()
  assert.equal((await context.request.get(new URL('/v1/templates', origin).href)).status(), 401)
  assert.deepEqual(errors, [])
  console.log(
    'PASS: local sign-in, import recovery, typing through failed activity, rate limit, rejection recovery, preview, save, simulated review, sharing, withdrawal, retirement and cross-tab sign-out',
  )
} finally {
  await browser.close()
}
