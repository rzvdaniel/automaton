import { ref } from 'vue'
import { getPublishedAppUrl, publicAppConfig } from '@/config/publicAppConfig'

// Apps published on this server's marketplace, shown on the website's Live pages.
// Only summary and description text is shown; an app's README or docs never render here (#2041).

interface MarketplaceAppItem {
  id: string
  name: string
  creatorPublicUsername?: string
  creatorDisplayName?: string
  summary?: string
  description?: string
  thumbnailUrl?: string
  category?: string
  tags?: string
  publicUrl?: string
  publishedAt?: string
  updatedAt?: string
  screenshots?: { imageUrl: string; sortOrder: number }[]
}

export interface LiveApp {
  id: string
  slug: string
  name: string
  author: string
  summary: string
  description: string
  icon: string
  screenshots: string[]
  category: string
  tags: string[]
  openUrl: string
  host: string
  published: string
  updated: string
}

// Thumbnail and screenshot addresses are paths on the API; absolute addresses are kept as they are.
export function resolveLiveAssetUrl(url?: string | null): string {
  if (!url) return ''
  if (/^(https?:|data:|blob:)/i.test(url)) return url
  return `${publicAppConfig.apiBaseUrl}${url.replace(/^\/+/, '')}`
}

export function splitLiveTags(tags?: string): string[] {
  return (tags ?? '').split(',').map((t) => t.trim()).filter(Boolean)
}

function formatLiveDate(value?: string): string {
  if (!value) return ''
  const time = new Date(value).getTime()
  if (Number.isNaN(time)) return ''
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric' }).format(new Date(time))
}

function hostOf(url: string): string {
  try {
    return new URL(url).hostname
  } catch {
    return ''
  }
}

export function toLiveApp(item: MarketplaceAppItem): LiveApp | null {
  const slug = item.publicUrl?.trim() || item.id
  if (!item || !item.id || !item.name) return null
  const openUrl = item.publicUrl?.trim() ? getPublishedAppUrl(item.publicUrl.trim()) : ''
  return {
    id: item.id,
    slug,
    name: item.name,
    author: item.creatorDisplayName?.trim() || item.creatorPublicUsername?.trim() || 'Unknown',
    summary: item.summary ?? '',
    description: item.description ?? '',
    icon: resolveLiveAssetUrl(item.thumbnailUrl),
    screenshots: (item.screenshots ?? [])
      .slice()
      .sort((a, b) => a.sortOrder - b.sortOrder)
      .map((s) => resolveLiveAssetUrl(s.imageUrl))
      .filter(Boolean)
      .slice(0, 8),
    category: item.category?.trim() || 'Other',
    tags: splitLiveTags(item.tags),
    openUrl,
    host: hostOf(openUrl),
    published: formatLiveDate(item.publishedAt),
    updated: formatLiveDate(item.updatedAt),
  }
}

export function matchesLiveSearch(app: LiveApp, query: string): boolean {
  const q = query.trim().toLowerCase()
  if (!q) return true
  return [app.name, app.summary, app.category, app.author, ...app.tags].some((t) => t.toLowerCase().includes(q))
}

export function useLiveApps() {
  const apps = ref<LiveApp[]>([])
  const loading = ref(true)
  const error = ref(false)

  async function load() {
    loading.value = true
    error.value = false
    try {
      const response = await fetch(`${publicAppConfig.apiBaseUrl}api/public/marketplace/apps?take=100`, {
        signal: AbortSignal.timeout(10000),
      })
      if (!response.ok) throw new Error(`HTTP ${response.status}`)
      const body: unknown = await response.json()
      if (!Array.isArray(body)) throw new Error('Expected a list response.')
      apps.value = (body as MarketplaceAppItem[]).map(toLiveApp).filter((a): a is LiveApp => !!a)
    } catch {
      error.value = true
    } finally {
      loading.value = false
    }
  }

  return { apps, loading, error, load }
}
