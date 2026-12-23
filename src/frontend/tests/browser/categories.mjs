// Run only against the isolated local simulation, using a synthetic operator.
import { strict as assert } from 'node:assert'
import { randomBytes } from 'node:crypto'
import { chromium } from 'playwright'
import { browserOptions, signInWithIdentity, simulationOrigin } from './identity-sign-in.mjs'

const origin = simulationOrigin()
const browser = await chromium.launch(browserOptions())
const page = await browser.newPage()
page.setDefaultTimeout(15000)
const button = name => page.getByRole('button', { name, exact: true })

async function exercise(category) {
  const key = 'check_' + [...randomBytes(10)].map(n => String.fromCharCode(97 + n % 26)).join('')
  await page.locator('#new').click()
  await page.locator('#category').selectOption(category)
  await page.locator('#key').fill(key)
  await page.locator('#name').fill('Synthetic ' + category)
  await page.locator('#purpose').fill('Local browser verification')
  await button('Next').click()
  if (category === 'MARKETING') {
    await page.locator('#body').fill('Our summer sale starts today. Get 20% off everything this weekend!')
  } else {
    await page.locator('#copyButtonText').fill('Copy pickup code')
    await page.locator('#exampleReference').fill('J1042')
    await page.locator('#expiration').fill('7')
    await page.locator('#security').uncheck()
  }
  await button('Next').click()
  await button('Next').click()
  await button('Validate').click()
  await page.locator('#issues').filter({ hasText: 'Local checks passed' }).waitFor()
  await button('Save draft').click()
  await page.waitForURL(url => url.searchParams.has('revision'))
  await page.locator('#submit:enabled').waitFor()
  assert.equal(await page.locator('#category').inputValue(), category)
  assert.equal(await page.locator('#category').isDisabled(), true)
  if (category === 'AUTHENTICATION') {
    assert.equal(await page.locator('#expiration').inputValue(), '7')
    assert.equal(await page.locator('#security').isChecked(), false)
    assert.equal(await page.locator('#exampleReference').inputValue(), 'J1042')
    assert.match(await page.locator('.bubble').innerText(), /Copy pickup code/)
    assert.match(await page.locator('.bubble').innerText(), /J1042-123456/)
  }
  await button('Submit for review').click()
  const dialog = page.getByRole('dialog')
  assert.ok((await dialog.innerText()).includes('local simulation'))
  await dialog.getByRole('button', { name: 'Submit', exact: true }).click()
  const refresh = button('Refresh review details')
  const publish = page.locator('#publish:enabled')
  await publish.or(refresh).first().waitFor()
  if (await refresh.isVisible()) await refresh.click()
  await publish.waitFor()
  assert.ok((await page.locator('#review').innerText()).includes(category))
  await page.locator('#reason').fill('End of category check')
  await button('Retire revision').click()
  await page.getByRole('dialog').getByRole('button', { name: 'Retire', exact: true }).click()
  await page.getByText('Access changes saved.').waitFor()
  await page.locator('#back').click()
  console.log('PASS', category, 'preview, save, simulated approval and retirement')
}

try {
  await page.goto(new URL('/templates', origin).href)
  await signInWithIdentity(page, origin)
  const session = await page.evaluate(async () => (await fetch('/v1/session', { cache: 'no-store' })).json())
  assert.equal(session.simulation, true)
  assert.ok(session.scope.startsWith('local:Simulated:'))
  await exercise('AUTHENTICATION')
  await exercise('MARKETING')
} finally {
  await browser.close()
}
