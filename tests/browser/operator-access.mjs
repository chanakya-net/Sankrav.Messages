// Only use isolated simulation with one independently approved Admin and a fresh recipient.
import { strict as assert } from 'node:assert'
import { randomUUID } from 'node:crypto'
import { chromium } from 'playwright'
import { enroll, inboxLink, newRecipient, register } from './invitation-mail.mjs'
import { browserOptions, completeIdentity, signInWithIdentity, simulationOrigin } from './identity-sign-in.mjs'

const origin = simulationOrigin()
const recipient = newRecipient()
const retry = process.env.MB_TEST_MFA_RETRY === '1'
const alias = 'manager-' + randomUUID().slice(0, 12)
const browser = await chromium.launch(browserOptions())
const admin = await browser.newPage({viewport:{width:1440,height:900}})
const manager = await browser.newPage({viewport:{width:390,height:844}})
const button = (p, name) => p.getByRole('button', {name, exact:true})
const session = p => p.evaluate(async () => {
  const {role, login, simulation, scope} = await (await fetch('/v1/session')).json()
  return {role, login, simulation, scope}
})
const capture = async (p, name) => {
  if (process.env.MB_ACCESS_EVIDENCE) await p.screenshot({path:process.env.MB_ACCESS_EVIDENCE + '/' + name + '.png'})
}
async function change(action) {
  await button(admin, action + ' for ' + alias).click()
  await admin.getByLabel('Reason', {exact:true}).fill('Synthetic access verification')
  await button(admin.getByRole('dialog'), action).click()
}

let step = 'Admin sign-in'
try {
  await admin.goto(new URL('/people', origin).href)
  await signInWithIdentity(admin, origin)
  const owner = await session(admin)
  assert.equal(owner.simulation, true)
  assert.equal(owner.role, 'Admin')
  step = 'Issue invitation'
  await admin.getByRole('link', {name:'Open Mailpit'}).waitFor()
  await button(admin, 'Invite Template Manager').click()
  await admin.getByLabel('Email address').fill(recipient.identifier)
  await admin.getByLabel('Operator alias').fill(alias)
  await admin.getByLabel('Reason', {exact:true}).fill('Prepare seasonal templates')
  const response = admin.waitForResponse(r => new URL(r.url()).pathname === '/v1/team/invitations')
  await button(admin, 'Create invitation').click()
  const created = await (await response).json()
  assert.ok(created.delivery === 'Queued' && !created.link && !created.code && !created.email)
  step = 'Mailpit invitation receipt'
  const link = await inboxLink(recipient.identifier,
    /https:\/\/messages\.sankrav\.test:5187\/join#[a-f0-9-]{36}\.[A-Za-z0-9_-]{43}\.mail/)
  await button(admin, 'Refresh').click()
  await admin.getByRole('row').filter({hasText:alias}).getByText(/Submitted to mail server/).waitFor()
  await button(admin, 'Revoke invitation for ' + alias).waitFor()
  await capture(admin, 'admin-people')
  step = 'Join and verify'
  let leaked = false
  manager.on('request', r => {
    const url = new URL(r.url())
    if (r.resourceType() === 'document') url.hash = ''
    const outbound = url.href + (r.postData() ?? '') + JSON.stringify(r.headers())
    if (url.origin !== origin.origin && outbound.includes(new URL(link).hash.split('.')[1])) leaked = true
  })
  await manager.goto(link)
  await manager.getByRole('heading', {name:'Join as a Template Manager'}).waitFor()
  assert.equal(await manager.getByLabel('Activation code').count(), 0)
  assert.equal(new URL(manager.url()).hash.length, 0)
  await capture(manager, 'manager-join')
  step = 'Register and verify through Mailpit'
  await register(manager, recipient)
  step = 'Authenticator enrollment and return to invitation'
  await enroll(manager, recipient, origin, retry)
  step = 'Sign in with newly enrolled authenticator'
  await button(manager, retry ? 'Retry with Sankrav Account' : 'Accept and continue with Sankrav Account').click()
  await completeIdentity(manager, origin, recipient)
  step = 'Automatic admission'
  const ready = manager.locator('#new')
  const delayed = manager.getByText(/Finishing account setup/)
  await ready.or(delayed).waitFor()
  if (await delayed.isVisible()) {
    await button(manager, 'Continue with Sankrav Account').click()
    await completeIdentity(manager, origin, recipient)
  }
  await ready.waitFor()
  assert.equal(leaked, false)
  assert.deepEqual(await session(manager), {role:'TemplateManager', login:alias, simulation:true, scope:owner.scope})
  assert.equal(new URL(manager.url()).pathname, '/templates')
  await capture(manager, 'manager-templates')
  step = 'Manager restrictions'
  assert.equal(await manager.locator('#import, mb-test-message, mb-publication').count(), 0)
  for (const path of ['/v1/team', '/v1/applications', '/v1/audit', '/v1/usage', '/v1/messages', '/v1/deliveries']) {
    assert.equal(await manager.evaluate(async url => (await fetch(url)).status, path), 403)
  }
  await manager.goto(new URL('/people', origin).href)
  await manager.getByRole('heading', {name:'Access restricted'}).waitFor()
  await capture(manager, 'manager-restriction')
  step = 'Disable and restore'
  await button(admin, 'Refresh').click()
  await change('Disable access')
  await button(admin, 'Restore access for ' + alias).waitFor()
  assert.ok([401,403].includes(await manager.evaluate(async () => (await fetch('/v1/session')).status)))
  await change('Restore access')
  await button(admin, 'Disable access for ' + alias).waitFor()
  assert.equal(await manager.evaluate(async () => (await fetch('/v1/session')).status), 401)
  console.log('Passed real Identity invitation, admission, restricted routes, disable and restore')
} catch {
  throw new Error('Operator journey failed during ' + step)
} finally {
  await browser.close()
}
