// A small OpenID Connect provider that plays Microsoft Entra for the company sign-in check (#2651).
// It approves every sign-in for one person and runs over HTTPS because Automaton refuses plain-HTTP providers.
// Stop the process or container to play a provider that is down. Settings come from the environment.
import { createServer } from 'node:https'
import { createSign, generateKeyPairSync, randomUUID } from 'node:crypto'
import { readFileSync } from 'node:fs'

const origin = required('PROVIDER_ORIGIN').replace(/\/$/, '')
const tenant = required('PROVIDER_TENANT')
const clientId = required('PROVIDER_CLIENT_ID')
const clientSecret = required('PROVIDER_CLIENT_SECRET')
const email = required('PROVIDER_PERSON_EMAIL')
const port = Number(process.env.PROVIDER_PORT ?? 8443)
const certDir = process.env.PROVIDER_CERT_DIR ?? '/certs'

const { privateKey, publicKey } = generateKeyPairSync('rsa', { modulusLength: 2048 })
const jwk = { ...publicKey.export({ format: 'jwk' }), kid: 'ci-key', use: 'sig', alg: 'RS256' }
const issuer = `${origin}/${tenant}/v2.0`
const codes = new Map()

function required(name) {
  const value = process.env[name]
  if (!value) throw new Error(`${name} is not set`)
  return value
}

const b64 = (value) => Buffer.from(typeof value === 'string' ? value : JSON.stringify(value)).toString('base64url')

function idToken(nonce) {
  const now = Math.floor(Date.now() / 1000)
  const head = b64({ alg: 'RS256', kid: 'ci-key', typ: 'JWT' })
  const body = b64({ iss: issuer, aud: clientId, iat: now, nbf: now, exp: now + 300, sub: 'ci-subject', oid: 'ci-object', tid: tenant, nonce, email, xms_edov: 'true', acct: '0' })
  const signature = createSign('RSA-SHA256').update(`${head}.${body}`).sign(privateKey).toString('base64url')
  return `${head}.${body}.${signature}`
}

function send(res, status, body) {
  res.writeHead(status, { 'content-type': 'application/json' })
  res.end(JSON.stringify(body))
}

async function readForm(req) {
  let text = ''
  for await (const chunk of req) text += chunk
  return new URLSearchParams(text)
}

async function token(req, res) {
  const form = await readForm(req)
  const issued = codes.get(form.get('code') ?? '')
  codes.delete(form.get('code') ?? '')
  if (form.get('grant_type') === 'refresh_token' && form.get('refresh_token') === 'ci-refresh') {
    return send(res, 200, { token_type: 'Bearer', access_token: 'access', expires_in: 3600, refresh_token: 'ci-refresh' })
  }
  if (!issued || form.get('client_secret') !== clientSecret || form.get('client_id') !== clientId) {
    return send(res, 400, { error: 'invalid_client', error_description: 'The client secret or code is wrong.' })
  }
  send(res, 200, { token_type: 'Bearer', access_token: 'access', expires_in: 3600, id_token: idToken(issued), refresh_token: 'ci-refresh' })
}

function authorize(url, res) {
  const query = url.searchParams
  if (query.get('client_id') !== clientId) return send(res, 400, { error: 'unauthorized_client' })
  const code = randomUUID()
  codes.set(code, query.get('nonce') ?? '')
  const back = new URL(query.get('redirect_uri'))
  back.searchParams.set('code', code)
  back.searchParams.set('state', query.get('state') ?? '')
  res.writeHead(302, { location: back.toString() })
  res.end()
}

const server = createServer({ key: readFileSync(`${certDir}/tls.key`), cert: readFileSync(`${certDir}/tls.crt`) }, async (req, res) => {
  const url = new URL(req.url, origin)
  const path = url.pathname
  try {
    if (path === `/${tenant}/v2.0/.well-known/openid-configuration`) {
      return send(res, 200, {
        issuer, authorization_endpoint: `${issuer}/authorize`, token_endpoint: `${issuer}/token`, jwks_uri: `${issuer}/keys`,
        response_types_supported: ['code'], subject_types_supported: ['public'], id_token_signing_alg_values_supported: ['RS256'],
      })
    }
    if (path === `/${tenant}/v2.0/keys`) return send(res, 200, { keys: [jwk] })
    if (path === `/${tenant}/v2.0/authorize`) return authorize(url, res)
    if (path === `/${tenant}/v2.0/token` && req.method === 'POST') return await token(req, res)
    send(res, 404, { error: 'not_found' })
  } catch {
    send(res, 500, { error: 'server_error' })
  }
})
server.listen(port, () => console.log(`test provider listening on ${port}`))
