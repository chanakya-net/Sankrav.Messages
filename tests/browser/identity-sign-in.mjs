// Real provider journey only against the disposable, explicitly approved synthetic operator.
import { strict as assert } from 'node:assert'
import { createHash, createHmac, X509Certificate } from 'node:crypto'
import { readFileSync } from 'node:fs'

export function simulationOrigin() {
  const origin = new URL(process.env.MB_TEST_ORIGIN || 'https://messages.sankrav.test:5187')
  assert.equal(origin.origin, 'https://messages.sankrav.test:5187')
  return origin
}

// For an isolated local test with private CA material, pin only the two expected public keys
// and resolve only the named test hosts without changing machine DNS or browser trust.
export function browserOptions() {
  const identityCertificate = process.env.MB_TEST_IDENTITY_TLS_CERT
  const adminCertificate = process.env.MB_TEST_ADMIN_TLS_CERT
  const options = { executablePath: process.env.MB_CHROMIUM }
  if (!identityCertificate && !adminCertificate) return options
  assert.ok(identityCertificate && adminCertificate, 'Both named TLS certificates must be pinned')
  const pin = path => createHash('sha256')
    .update(new X509Certificate(readFileSync(path)).publicKey.export({type:'spki', format:'der'}))
    .digest('base64')
  return {
    ...options,
    args: [
      '--host-resolver-rules=MAP accounts.sankrav.test 127.0.0.1, MAP messages.sankrav.test 127.0.0.1',
      '--ignore-certificate-errors-spki-list=' + [pin(identityCertificate), pin(adminCertificate)].join(','),
    ],
  }
}

function testCredentials() {
  const identifier = process.env.MB_TEST_IDENTITY_IDENTIFIER
  const password = process.env.MB_TEST_IDENTITY_PASSWORD
  const totp = process.env.MB_TEST_IDENTITY_TOTP_SECRET
  assert.ok(identifier && password && totp, 'Configure an approved synthetic Sankrav Account with its test authenticator')
  return { identifier, password, totp }
}

export function totpCode(secret) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
  const bytes = []
  let accumulator = 0
  let bits = 0
  for (const letter of secret.toUpperCase().replace(/=+$/, '')) {
    const value = alphabet.indexOf(letter)
    assert.ok(value >= 0, 'Authenticator fixture must be base32')
    accumulator = (accumulator << 5) | value
    bits += 5
    if (bits >= 8) {
      bits -= 8
      bytes.push((accumulator >> bits) & 255)
    }
  }
  assert.ok(bytes.length >= 16, 'Authenticator fixture too short')
  const counter = Buffer.alloc(8)
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)))
  const digest = createHmac('sha1', Buffer.from(bytes)).update(counter).digest()
  const offset = digest[digest.length - 1] & 15
  return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1000000).padStart(6, '0')
}

export async function signInWithIdentity(page, origin) {
  await page.getByRole('button', { name: 'Continue with Sankrav Account', exact: true }).click()
  await completeIdentity(page, origin, testCredentials())
  await page.getByRole('button', { name: 'Overview', exact: true }).waitFor()
}

export async function completeIdentity(page, origin, credentials) {
  const issuer = new URL(process.env.MB_TEST_IDENTITY_ORIGIN || 'https://accounts.sankrav.test:8443')
  assert.equal(issuer.origin, 'https://accounts.sankrav.test:8443')
  await page.waitForURL(url => url.origin === issuer.origin || url.searchParams.get('complete') === '1')
  for (let step = 0; step < 5 && new URL(page.url()).origin === issuer.origin; step++) {
    const password = page.locator('#signin-password')
    const code = page.locator('#mfa-totp-code')
    const proceed = page.locator('form[action*="handler=Continue"] button')
    await password.or(code).or(proceed).waitFor()
    assert.equal(new URL(page.url()).origin, issuer.origin)
    if (await password.isVisible()) {
      await page.locator('#signin-identifier').fill(credentials.identifier)
      await password.fill(credentials.password)
      await password.locator('xpath=ancestor::form').locator('button[type=submit]').click()
    } else if (await code.isVisible()) {
      await code.fill(totpCode(credentials.totp))
      await code.locator('xpath=ancestor::form').locator('button[type=submit]').click()
    } else {
      await proceed.click()
    }
  }
  await page.waitForURL(url => url.origin === origin.origin)
}
