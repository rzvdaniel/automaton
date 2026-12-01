// Shared display helpers for the Catalog and Live pages (#2041).
// Cover tones follow the owner-approved mocks; unknown categories get the neutral tone.

// Two-letter mark shown when an app has no icon, on the orange wash.
export function initialsOf(name: string): string {
  const mark = name.replace(/^Automaton\s+/i, '').split(/\s+/).filter(Boolean)
    .map((w) => w[0]!.toUpperCase()).join('').slice(0, 2)
  return mark || '?'
}

const COVER_TONES: Record<string, [string, string]> = {
  games: ['#dfeee9', '#b9dad0'],
  monitoring: ['#e5ece6', '#c9d9cd'],
  maintenance: ['#f7e6d8', '#efcfb4'],
  publishing: ['#ebe7f3', '#d6cfe6'],
}
const NEUTRAL_TONE: [string, string] = ['#efede7', '#d8d5cc']

// Soft cover shown when an app has no screenshot, in the category's tone.
export function coverTone(category: string): string {
  const [from, to] = COVER_TONES[category.trim().toLowerCase()] ?? NEUTRAL_TONE
  return `linear-gradient(135deg, ${from}, ${to})`
}

// Plain-text paragraphs for the About section. Descriptions are rendered with
// interpolation only, so markdown stays readable text and never becomes markup.
export function splitParagraphs(text: string): string[] {
  return text.split(/\n\s*\n/).map((p) => p.trim()).filter(Boolean)
}

export interface CategoryCount {
  name: string
  count: number
}

// The category row shows All plus the 4 categories with the most apps; the
// rest hide behind More. Ties break alphabetically so the row is stable.
export const TOP_CATEGORY_PILLS = 4

export function splitTopCategories(counts: CategoryCount[]): { pills: string[]; more: string[] } {
  const sorted = counts
    .slice()
    .sort((a, b) => b.count - a.count || a.name.localeCompare(b.name))
    .map((c) => c.name)
  if (sorted.length <= TOP_CATEGORY_PILLS) return { pills: sorted, more: [] }
  return { pills: sorted.slice(0, TOP_CATEGORY_PILLS), more: sorted.slice(TOP_CATEGORY_PILLS) }
}
