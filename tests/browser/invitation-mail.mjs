// Synthetic accounts and loopback Mailpit only. Never log the email, credentials or recovery screens.
import { strict as assert } from 'node:assert'
import { randomBytes } from 'node:crypto'
import { setTimeout as wait } from 'node:timers/promises'
import { identityOrigin, totpCode } from './identity-sign-in.mjs'

export function newRecipient() {
  return {
    identifier: 'operator-' + randomBytes(10).toString('hex') + '@sankrav.test',
    password: randomBytes(22).toString('base64url') + 'aA1!',
  }
}

async function request(path) {
  const port = process.env.MB_TEST_MAILPIT_PORT || '8125'
  assert.match(port, /^\d{1,5}$/)
  const response = await fetch('http://127.0.0.1:' + port + '/api/v1/' + path,
    { redirect:'error', signal:AbortSignal.timeout(4000) })
  assert.ok(response.ok)
  return response.json()
}

async function messages(recipient) {
  assert.match(recipient, /^[a-z0-9-]+@sankrav\.test$/)
  const list = await request('search?query=' + encodeURIComponent('to:' + recipient))
  const matches = list.messages.filter(item => item.To.some(to => to.Address === recipient))
  assert.ok(matches.every(item => item.To.length === 1))
  return Promise.all(matches.map(item => request('message/' + encodeURIComponent(item.ID))))
}

export async function invitationMail(recipient) {
  for (let attempt = 0; attempt < 90; attempt++) {
    const inbox = await messages(recipient)
    if (inbox.length) {
      assert.equal(inbox.length, 1)
      const mail = inbox[0]
      const links = mail.Text.match(/https:\/\/accounts\.sankrav\.test:8443\/Account\/Invitation#[a-f0-9-]{36}\.[A-Za-z0-9_-]{43}(?=\s|$)/g)
      const codes = [...mail.Text.matchAll(/Invitation code: (\d{8})\b/g)]
      assert.equal(links?.length, 1)
      assert.equal(codes.length, 1)
      assert.ok(!mail.Text.includes('/Account/Verify'))
      return { link:links[0], code:codes[0][1], id:mail.ID }
    }
    await wait(500)
  }
  throw new Error('Invitation did not arrive in local Mailpit')
}

export async function verifyMailbox(recipient, original) {
  const inbox = await messages(recipient)
  // A security notice about adding a factor is expected. It is not a verification challenge.
  const invitations = inbox.filter(mail => /Invitation code:|\/Account\/Invitation#/i.test(mail.Text))
  const enrollments = inbox.filter(mail => /Sankrav verification code:|\/Account\/Verify|confirm your registration/i.test(mail.Text))
  assert.equal(invitations.length, 1)
  assert.equal(invitations[0].ID, original.id)
  assert.equal(enrollments.length, 0)
}

export async function openInvitation(page, mail, user) {
  const issuer = identityOrigin()
  const target = new URL(mail.link)
  assert.equal(target.origin, issuer.origin)
  assert.equal(target.pathname, '/Account/Invitation')
  // The email is plain text. Open its actual URL, then rely solely on the rendered controls.
  await page.goto(mail.link, {waitUntil:'commit'})
  await page.locator('#invitation-register').waitFor()
  assert.equal(new URL(page.url()).origin, issuer.origin)
  assert.equal(new URL(page.url()).hash, '')
  const masked = await page.locator('[data-masked-destination]').getAttribute('data-masked-destination')
  const [local, domain] = user.identifier.split('@')
  assert.equal(masked, local[0] + '***' + local.at(-1) + '@' + domain)
  assert.equal(await page.locator('input[name=destination],input[name=email],input[type=email],input[type=tel]').count(), 0)
  assert.equal(await page.locator('#mfa-first-code,#mfa-totp-code').count(), 0)
  return masked
}

async function submit(page, user, code) {
  assert.equal(new URL(page.url()).origin, identityOrigin().origin)
  const form = page.locator('#invitation-register')
  await form.locator('[name=name]').fill('Template Author')
  await form.locator('[name=password]').fill(user.password)
  await form.locator('[name=accepted]').check()
  await form.locator('[name=code]').fill(code)
  const response = page.waitForResponse(r => r.request().method() === 'POST'
    && new URL(r.url()).searchParams.get('handler') === 'Register')
  await form.getByRole('button', {name:'Create account and join', exact:true}).click()
  return (await response).status()
}

export async function rejectWrongCode(page, user, mail) {
  const wrong = (mail.code[0] === '0' ? '1' : '0') + mail.code.slice(1)
  assert.equal(await submit(page, user, wrong), 200)
  await page.locator('#error-summary').waitFor()
  await page.locator('#invitation-register').waitFor()
  assert.equal(await page.locator('[data-mfa-key],#invitation-continue,[data-recovery-codes]').count(), 0)
  await verifyMailbox(user.identifier, mail)
}

export async function register(page, user, mail) {
  assert.ok([302, 303].includes(await submit(page, user, mail.code)))
  await page.locator('[data-mfa-key=true]').waitFor()
  await page.locator('.qr-stage svg').waitFor()
  assert.equal(await page.locator('#invitation-register,#signin-password,#mfa-totp-code').count(), 0)
  await verifyMailbox(user.identifier, mail)
}

export async function enroll(page) {
  assert.equal(new URL(page.url()).origin, identityOrigin().origin)
  const key = (await page.locator('[data-mfa-key=true]').innerText()).toUpperCase().replace(/[^A-Z2-7]/g, '')
  await page.locator('#mfa-first-code').fill(totpCode(key))
  await page.getByRole('button', {name:'Confirm and enable authenticator', exact:true}).click()
  const recovery = page.locator('[data-recovery-codes=shown-once]')
  await recovery.waitFor()
  assert.ok(await recovery.locator('li').count() > 0)
  assert.equal(await page.locator('[data-mfa-key],#mfa-first-code,#signin-password').count(), 0)
}
