// Prints a fresh RSA key as the <RSAKeyValue> XML the API reads for AuthenticationSettings (CI only, never stored).
import { generateKeyPairSync } from 'node:crypto'

const jwk = generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ format: 'jwk' })
const std = (value) => Buffer.from(value, 'base64url').toString('base64')
const part = (tag, key) => `<${tag}>${std(jwk[key])}</${tag}>`
console.log(`<RSAKeyValue>${part('Modulus', 'n')}${part('Exponent', 'e')}${part('P', 'p')}${part('Q', 'q')}${part('DP', 'dp')}${part('DQ', 'dq')}${part('InverseQ', 'qi')}${part('D', 'd')}</RSAKeyValue>`)
