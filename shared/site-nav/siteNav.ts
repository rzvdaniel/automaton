// The menu of automaton.monster. Catalog and Live apps are website pages (#2041);
// the App Store that used to share this list is retired (#1931).
// `path` is a page of the website (a router link); `href` is a full URL.

export type SiteNavKey = 'product' | 'use-cases' | 'catalog' | 'live-apps' | 'services' | 'docs' | 'blog' | 'github'

export interface SiteNavItem {
  key: SiteNavKey
  label: string
  path?: string
  href?: string
  external?: boolean
}

export interface SiteNavUrls {
  docsUrl: string
  githubUrl: string
  blogUrl?: string
  servicesUrl?: string
}

const defaultBlogUrl = 'https://blog.automaton.monster'
const defaultServicesUrl = 'https://services.automaton.monster'

export function buildSiteNav({
  docsUrl,
  githubUrl,
  blogUrl = defaultBlogUrl,
  servicesUrl = defaultServicesUrl,
}: SiteNavUrls): SiteNavItem[] {
  return [
    { key: 'product', label: 'Product', path: '/product' },
    { key: 'use-cases', label: 'Use cases', path: '/use-cases' },
    { key: 'catalog', label: 'Catalog', path: '/catalog' },
    { key: 'live-apps', label: 'Live apps', path: '/live' },
    { key: 'services', label: 'Services', href: servicesUrl },
    { key: 'docs', label: 'Docs', href: docsUrl },
    { key: 'blog', label: 'Blog', href: blogUrl },
    { key: 'github', label: 'GitHub', href: githubUrl, external: true },
  ]
}
