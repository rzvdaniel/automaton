import { createHmac } from 'node:crypto'

const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'

export function totp(secret: string, stepOffset = 0): string {
  let bits = ''
  for (const c of secret) bits += alphabet.indexOf(c).toString(2).padStart(5, '0')
  const key = Buffer.from(bits.match(/.{8}/g)!.map((b) => parseInt(b, 2)))
  const counter = Buffer.alloc(8)
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000) + stepOffset))
  const h = createHmac('sha1', key).update(counter).digest()
  const o = h[h.length - 1] & 15
  const n = (h.readUInt32BE(o) & 0x7fffffff) % 1_000_000
  return String(n).padStart(6, '0')
}

export async function nextStep(): Promise<void> {
  const wait = 30000 - (Date.now() % 30000) + 500
  await new Promise((r) => setTimeout(r, wait))
}

export function secretFrom(text: string): string {
  const line = text.split('\n').map((l) => l.trim()).find((l) => /^[A-Z2-7 ]{16,}$/.test(l))
  if (!line) throw new Error('the two-factor key was not found on the page')
  return line.replace(/ /g, '')
}
