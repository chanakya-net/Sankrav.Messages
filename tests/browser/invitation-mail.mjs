// Synthetic accounts and loopback Mailpit only. Keep messages, credentials and recovery screens out of logs.
import { strict as assert } from 'node:assert'
import { randomBytes } from 'node:crypto'
import { setTimeout as wait } from 'node:timers/promises'
import { completeIdentity, totpCode } from './identity-sign-in.mjs'

export function newRecipient() {
  return {
    identifier: 'operator-' + randomBytes(10).toString('hex') + '@sankrav.test',
    password: randomBytes(22).toString('base64url') + 'aA1!',
  }
}

export async function inboxLink(recipient, pattern) {
  assert.match(recipient, /^[a-z0-9-]+@sankrav\.test$/)
  const port = process.env.MB_TEST_MAILPIT_PORT || '8125'
  assert.match(port, /^\d{1,5}$/)
  const base = 'http://127.0.0.1:' + port + '/api/v1/'
  const request = async path => {
    const response = await fetch(base + path, { redirect: 'error', signal: AbortSignal.timeout(4000) })
    assert.ok(response.ok)
    return response.json()
  }
  for (let attempt = 0; attempt < 60; attempt++) {
    const list = await request('search?query=' + encodeURIComponent('to:' + recipient))
    for (const item of list.messages) {
      if (item.To.length !== 1 || item.To[0].Address !== recipient) continue
      const mail = await request('message/' + encodeURIComponent(item.ID))
      const link = mail.Text.match(pattern)
      if (link) return link[0]
    }
    await wait(500)
  }
  throw new Error('Expected message did not arrive in local Mailpit')
}

async function setupTab(join, name) {
  const target = join.getByRole('link', {name, exact:true})
  const [page] = await Promise.all([join.context().waitForEvent('page'), target.click()])
  await page.waitForURL(url => url.origin === 'https://accounts.sankrav.test:8443')
  return page
}

export async function register(join, user) {
  const page = await setupTab(join, 'Create a Sankrav Account')
  await page.fill('[name=name]', 'Template Author')
  await page.fill('[name=destination]', user.identifier)
  await page.fill('[name=password]', user.password)
  await page.check('[name=accepted]')
  await page.getByRole('button', {name:'Send verification code'}).click()
  await page.waitForURL('**/Account/Verify?**')
  const verify = await inboxLink(user.identifier,
    /https:\/\/accounts\.sankrav\.test:8443\/Account\/Verify#Enrollment\.[a-f0-9]{32}\.[A-F0-9]{64}/)
  await page.goto(verify)
  await page.getByRole('button', {name:'Confirm'}).click()
  await page.getByText('All set').waitFor()
  await page.close()
}

export async function enroll(join, user, origin, retry) {
  if (retry) {
    await join.getByRole('button', {name:'Accept and continue with Sankrav Account'}).click()
    await completeIdentity(join, origin, user)
    await join.getByRole('button', {name:'Retry with Sankrav Account'}).waitFor()
    assert.equal(await join.locator('nav').count(), 0)
  }
  const page = await setupTab(join, 'Set up an authenticator')
  const setup = page.locator('#mfa-begin-button')
  const password = page.locator('#signin-password')
  await setup.or(password).waitFor()
  if (await password.isVisible()) {
    await page.fill('#signin-identifier', user.identifier)
    await password.fill(user.password)
    await page.getByRole('button', {name:'Sign in', exact:true}).click()
    await page.waitForURL('**/Account/SignIn?**')
    await page.goto('https://accounts.sankrav.test:8443/Account/Security')
  }
  await setup.click()
  user.totp = (await page.locator("[data-mfa-key='true']").innerText()).toUpperCase().replace(/[^A-Z2-7]/g, '')
  await page.fill('#mfa-first-code', totpCode(user.totp))
  await page.getByRole('button', {name:'Confirm and enable authenticator'}).click()
  await page.locator("[data-recovery-codes='shown-once']").waitFor()
  await page.close()
  // Avoid replaying the enrollment code for the fresh login challenge.
  await wait(31000 - Date.now() % 30000)
}
