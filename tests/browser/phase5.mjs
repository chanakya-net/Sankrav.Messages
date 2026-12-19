// Run only against the disposable, seeded local simulation.
import { strict as assert } from 'node:assert'
import { chromium } from 'playwright'

const origin = new URL(process.env.MB_TEST_ORIGIN || 'https://localhost:5187')
assert.equal(origin.protocol, 'https:')
assert.ok(['127.0.0.1', 'localhost'].includes(origin.hostname))
const browser = await chromium.launch({ executablePath: process.env.MB_CHROMIUM })
const page = await browser.newPage({ignoreHTTPSErrors: true, viewport: {width: 360, height: 760}})
const button = name => page.getByRole('button', {name, exact: true})
const errors = []
page.on('pageerror', error => errors.push(error.message))
page.on('response', r => {
  if (r.status() >= 400 && r.url().includes('/v1/') && !r.url().endsWith('/session')) errors.push(r.status())
})
page.setDefaultTimeout(15000)
try {
  await page.goto(origin.href)
  await page.getByLabel('Account').fill(process.env.MB_TEST_OPERATOR)
  await page.getByLabel('Password', {exact:true}).fill(process.env.MB_TEST_PASSWORD)
  await page.keyboard.press('Enter')
  await button('Overview').waitFor()
  const session = await (await page.request.get(new URL('/v1/session', origin).href)).json()
  assert.ok(session.simulation && session.scope.startsWith('local:Simulated:'))
  await button('Overview').focus()
  await page.keyboard.press('Enter')
  const overviewRequests = []
  const observe = request => {
    if (new URL(request.url()).pathname === '/v1/messages') overviewRequests.push(request.url())
  }
  page.on('request', observe)
  const snapshot = page.getByText(/Snapshot [0-9]+/)
  const previous = await snapshot.innerText()
  await page.route('**/v1/usage*', route => route.abort(), {times:1})
  await button('Refresh').click()
  await page.getByText(/Refresh failed. Data may be stale/).waitFor()
  assert.equal(await snapshot.innerText(), previous)
  await button('Try again').click()
  await button('Try again').waitFor({state:'hidden'})
  page.off('request', observe)
  assert.deepEqual(overviewRequests, [])
  await button('View retail usage').click()
  await page.getByText('Message history', {exact:true}).waitFor()
  assert.equal(await page.locator('select[name=application]').inputValue(), 'retail')
  const download = page.waitForEvent('download')
  await button('Export CSV').click()
  assert.equal((await download).suggestedFilename(), 'usage.csv')
  await button('Applications').click()
  await page.getByText('Merchants · shop-demo').waitFor()
  const activity = page.waitForRequest(request => request.url().endsWith('/v1/applications/garage/budget')
    && request.headers()['x-activity'] === 'user')
  await page.getByRole('combobox', {name:'Application'}).selectOption('garage')
  await activity
  await page.getByRole('heading', {name:'garage'}).waitFor()
  await button('Budgets and reconciliation').click()
  await page.getByRole('heading', {name:'Budgets and reconciliation'}).waitFor()
  await page.getByRole('combobox', {name:'Application'}).selectOption('retail')
  const refresh = page.waitForRequest(request => request.url().endsWith('/v1/applications'))
  await button('Refresh balances').click()
  assert.equal((await refresh).headers()['x-activity'], 'user')
  const kind = page.locator('select[name=kind]')
  for (const action of ['Charge', 'Settle', 'Refund']) {
    await kind.selectOption(action)
    for (const field of ['evidence', 'entry', 'dispatch', 'attempt']) {
      const required = ['dispatch', 'attempt'].includes(field) === (action === 'Settle')
      assert.equal(await page.locator('[name=' + field + ']').evaluate(input => input.required), required, action + ' ' + field)
    }
  }
  await kind.selectOption('Limit')
  await page.getByLabel('Amount in INR').fill('0.230')
  await page.locator('[name=reason]').fill('Browser preview')
  await button('Preview change').click()
  await page.getByRole('dialog').getByText(/₹0.230/).waitFor()
  await button('Cancel').click()
  await button('Preview change').click()
  await button('Save change').click()
  await page.getByText(/Saved · retail/).waitFor()
  await page.getByText(/Browser preview/).first().waitFor()
  await kind.selectOption('Unfreeze')
  assert.equal(await page.getByLabel('Amount in INR').count(), 0)
  if (session.scope === 'local:Simulated:123') {
    const revision = Math.floor(Date.now() / 1000)
    const statement = async (rev, amount) => {
      await page.getByLabel('Monthly JSON statement').fill(JSON.stringify({
        account:'123', application:'retail', month:'2026-01-01', revision:rev, currency:'INR',
        reference:'browser-' + rev, lines:[{key:'base', amount}], discount:0, adjustment:0, tax:0, total:amount
      }))
      await button('Preview statement').click()
      await page.getByRole('dialog').getByText(/Pending ₹0.000/).waitFor()
      await button('Import').click()
      await page.locator('summary').filter({hasText:'Revision ' + rev}).waitFor()
    }
    await statement(revision, 3)
    const original = page.locator('summary').filter({hasText:'Revision ' + revision})
    assert.match(await original.innerText(), /Finance hold/)
    await statement(revision + 1, 0)
    await page.locator('summary').filter({hasText:'Revision ' + (revision + 1)}).click()
    const reason = page.getByRole('textbox', {name:'Release reason'})
    for (const blank of ['', '   ']) {
      await reason.fill(blank)
      await button('Recheck and release').click()
      assert.equal(await reason.evaluate(input => input.validity.valid), false)
      assert.equal(await page.getByRole('dialog').count(), 0)
    }
    await reason.fill('Verified corrected evidence')
    await button('Recheck and release').click()
    await button('Release').click()
    await original.filter({hasText:'Released'}).waitFor()
    console.log('PASS statement preview, freeze, replacement and release')
  }
  await button('Exceptions and audit').click()
  await page.locator('summary').filter({hasText:'Operator audit'}).click()
  await page.getByText('Consent activity').waitFor()
  await page.setViewportSize({width:1280,height:900})
  await button('Templates').click()
  await button('+ New utility template').waitFor()
  assert.deepEqual(errors, [])
  console.log('PASS six screens, keyboard, mobile, drill-down, CSV, merchant switch, budget preview/cancel/save and audit')
} catch (error) {
  console.log(errors)
  throw error
} finally {
  await browser.close()
}
