// Only use isolated simulation with one independently approved Admin and a fresh recipient.
import { strict as assert } from 'node:assert'
import { randomUUID } from 'node:crypto'
import { setTimeout as wait } from 'node:timers/promises'
import { chromium } from 'playwright'
import { enroll, invitationMail, newRecipient, openInvitation, register, rejectWrongCode, verifyMailbox } from './invitation-mail.mjs'
import { browserOptions, continueInvitation, identityOrigin, signInWithIdentity, simulationOrigin } from './identity-sign-in.mjs'

const origin = simulationOrigin()
const issuer = identityOrigin()
const recipient = newRecipient()
const alias = 'manager-' + randomUUID().slice(0, 12)
const browser = await chromium.launch(browserOptions())
const admin = await browser.newPage({viewport:{width:1440,height:900}, locale:'en-IN'})
const manager = await browser.newPage({viewport:{width:390,height:844}, locale:'en-IN'})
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

async function create() {
  await admin.getByRole('link', {name:'Open Mailpit'}).waitFor()
  await button(admin, 'Invite Template Manager').click()
  await admin.getByLabel('Email address').fill(recipient.identifier)
  await admin.getByLabel('Operator alias').fill(alias)
  await admin.getByLabel('Reason', {exact:true}).fill('Prepare seasonal templates')
  const response = admin.waitForResponse(r => new URL(r.url()).pathname === '/v1/team/invitations')
  await button(admin, 'Create invitation').click()
  const issued = await response
  assert.equal(issued.status(), 201)
  const created = await issued.json()
  assert.ok(created.delivery === 'Queued' && !created.link && !created.code && !created.email)
  await admin.getByText(/Invitation created/).waitFor()
}

async function submitted() {
  // Scope the list so repeated runs remain independent of previous synthetic invitees and page size.
  await admin.locator('input[name=alias]').fill(alias)
  for (let attempt = 0; attempt < 35; attempt++) {
    const response = admin.waitForResponse(r => new URL(r.url()).pathname === '/v1/team'
      && new URL(r.url()).searchParams.get('alias') === alias)
    await button(admin, 'Refresh').click()
    const {items} = await (await response).json()
    const item = items.find(x => x.alias === alias && x.kind === 'Invitation')
    assert.ok(item && !item.email && !item.code && !item.link && item.delivery !== 'Failed')
    if (item.delivery === 'Submitted') {
      await admin.getByRole('row').filter({hasText:alias}).getByText(/Submitted to mail server/).waitFor()
      await button(admin, 'Revoke invitation for ' + alias).waitFor()
      assert.ok(item.maskedEmail && item.maskedEmail !== recipient.identifier)
      return item.maskedEmail
    }
    await wait(1000)
  }
  throw new Error('Invitation mail status did not reach Submitted')
}

function observe(mail) {
  const ticket = new URL(mail.link).hash.slice(1)
  let leaked = false
  let unexpected = false
  let handoff = ''
  let starts = 0
  let completions = 0
  let mfa = 0
  manager.on('request', request => {
    const url = new URL(request.url())
    const body = request.postData() ?? ''
    const headers = JSON.stringify(request.headers())
    // Browser navigation events may contain a fragment. HTTP request targets never should.
    url.hash = ''
    const target = url.href + headers
    if ([ticket, mail.code, recipient.password].some(secret => target.includes(secret))) leaked = true
    if (url.origin === origin.origin) {
      if ([ticket, mail.code, recipient.identifier, recipient.password].some(secret => body.includes(secret))) leaked = true
      if (url.pathname === '/auth/identity/start') unexpected = true
      if (url.pathname === '/auth/identity/complete') completions++
      if (url.pathname === '/auth/identity/invitation') {
        starts++
        handoff = request.postDataJSON().handoff
      }
    } else if (url.origin === issuer.origin) {
      if (/^\/Account\/(?:Create|SignIn|Verify|VerifyAdditional|Security)(?:\/|$)/i.test(url.pathname)) unexpected = true
      if (url.pathname === '/Account/Invitation' && url.searchParams.get('handler') === 'Confirm') mfa++
    } else unexpected = true
    if (handoff && (target.includes(handoff) || (url.pathname !== '/auth/identity/invitation' && body.includes(handoff)))) leaked = true
  })
  return () => {
    assert.equal(leaked, false)
    assert.equal(unexpected, false)
    assert.equal(manager.context().pages().length, 1)
    assert.deepEqual([starts, completions, mfa], [1, 1, 1])
  }
}

let step = 'Admin sign-in'
try {
  await admin.goto(new URL('/people', origin).href)
  await signInWithIdentity(admin, origin)
  const owner = await session(admin)
  assert.equal(owner.simulation, true)
  assert.equal(owner.role, 'Admin')
  step = 'Issue invitation'
  await create()
  step = 'Read single invitation and eight-digit code in Mailpit'
  const mail = await invitationMail(recipient.identifier)
  step = 'Check submitted status and masked address'
  const masked = await submitted()
  await capture(admin, 'admin-people')
  const verifyTraffic = observe(mail)
  step = 'Open email link with fixed destination'
  const destination = await openInvitation(manager, mail, recipient)
  assert.equal(destination, masked)
  await capture(manager, 'manager-join')
  step = 'Reject wrong invitation code'
  await rejectWrongCode(manager, recipient, mail)
  step = 'Verify address and create account with original code'
  await register(manager, recipient, mail)
  step = 'Inline authenticator enrollment and recovery codes'
  await enroll(manager)
  step = 'Continue to Templates without another sign-in or MFA'
  await continueInvitation(manager, origin)
  step = 'Validate admission and absence of a separate registration challenge'
  verifyTraffic()
  await verifyMailbox(recipient.identifier, mail)
  assert.deepEqual(await session(manager), {role:'TemplateManager', login:alias, simulation:true, scope:owner.scope})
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
  console.log('Passed fixed-address signup, wrong-code rejection, one invitation, zero enrollment emails, one MFA, automatic entry, disable and restore')
} catch {
  throw new Error('Operator journey failed during ' + step)
} finally {
  await browser.close()
}
