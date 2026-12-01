import { describe, expect, it } from 'vitest'
import { coverTone, initialsOf, splitParagraphs, splitTopCategories } from './appDisplay'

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

  it('pills the 4 biggest categories and hides the rest behind More', () => {
    const counts = [
      { name: 'Games', count: 9 },
      { name: 'Space', count: 1 },
      { name: 'Monitoring', count: 7 },
      { name: 'Education', count: 2 },
      { name: 'Maintenance', count: 5 },
      { name: 'Publishing', count: 4 },
    ]
    expect(splitTopCategories(counts)).toEqual({
      pills: ['Games', 'Monitoring', 'Maintenance', 'Publishing'],
      more: ['Education', 'Space'],
    })
    expect(splitTopCategories([
      { name: 'Games', count: 2 },
      { name: 'Space', count: 2 },
    ])).toEqual({ pills: ['Games', 'Space'], more: [] })
  })
})
