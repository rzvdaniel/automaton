import { describe, expect, it } from 'vitest'
import { coverTone, initialsOf, splitParagraphs } from './appDisplay'

describe('appDisplay', () => {
  it('builds a two-letter mark from the name', () => {
    expect(initialsOf('Server Keeper')).toBe('SK')
    expect(initialsOf('Automaton Heartbeat')).toBe('H')
    expect(initialsOf('Ghost')).toBe('G')
    expect(initialsOf('')).toBe('?')
  })

  it('tones a missing screenshot by category, neutral when unknown', () => {
    expect(coverTone('Games')).toBe('linear-gradient(135deg, #dfeee9, #b9dad0)')
    expect(coverTone('monitoring')).toContain('#e5ece6')
    expect(coverTone('Something else')).toBe('linear-gradient(135deg, #efede7, #d8d5cc)')
  })

  it('splits a description into blank-line paragraphs', () => {
    expect(splitParagraphs('One.\n\nTwo.\n\nThree.')).toEqual(['One.', 'Two.', 'Three.'])
    expect(splitParagraphs('Single block.')).toEqual(['Single block.'])
    expect(splitParagraphs('  ')).toEqual([])
  })
})
