export const passwordRule = 'At least 12 characters, with an uppercase letter, a lowercase letter, a number and a symbol.'

export function meetsPasswordRule(value: string): boolean {
  return value.length >= 12 && /[a-z]/.test(value) && /[A-Z]/.test(value) && /[0-9]/.test(value) && /[^a-zA-Z0-9]/.test(value)
}
