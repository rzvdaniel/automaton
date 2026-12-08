// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { buildSiteNav } from '@site-nav/siteNav'
import footer from '../components/site/b/BFooter.vue?raw'
import { routes } from './index'

const router = createRouter({ history: createMemoryHistory(), routes })

describe('catalog and live routes', () => {
  it.each([
    ['/catalog', 'catalog'],
    ['/catalog/server-console', 'catalog-app'],
    ['/live', 'live-apps'],
    ['/live/harbour', 'live-app'],
  ])('renders %s inside the website instead of redirecting it', (path, name) => {
    const resolved = router.resolve(path)
    expect(resolved.name).toBe(name)
    expect(resolved.matched.length).toBeGreaterThan(0)
    expect(resolved.matched.every((record) => !record.redirect && !record.beforeEnter)).toBe(true)
  })

  it('keeps the header Catalog and Live apps links on the website', () => {
    const nav = buildSiteNav({ docsUrl: 'https://automaton.monster/docs', githubUrl: 'https://github.com/rzvdaniel/automaton' })
    const catalog = nav.find((item) => item.key === 'catalog')
    const live = nav.find((item) => item.key === 'live-apps')
    expect(catalog?.path).toBe('/catalog')
    expect(catalog?.href).toBeUndefined()
    expect(live?.path).toBe('/live')
    expect(live?.href).toBeUndefined()
    expect(router.resolve(catalog!.path!).name).toBe('catalog')
    expect(router.resolve(live!.path!).name).toBe('live-apps')
  })

  it('shows Blog between Docs and GitHub with the blog address', () => {
    const nav = buildSiteNav({
      docsUrl: 'https://automaton.monster/docs',
      blogUrl: 'https://blog.automaton.monster',
      githubUrl: 'https://github.com/rzvdaniel/automaton',
    })
    expect(nav.map((item) => item.key).slice(-4)).toEqual(['docs', 'blog', 'hire', 'github'])
    expect(nav.find((item) => item.key === 'blog')?.href).toBe('https://blog.automaton.monster')
  })

  it('defaults the Blog link so shared-menu consumers without a blog URL keep building', () => {
    const nav = buildSiteNav({ docsUrl: 'https://automaton.monster/docs', githubUrl: 'https://github.com/rzvdaniel/automaton' })
    expect(nav.find((item) => item.key === 'blog')?.href).toBe('https://blog.automaton.monster')
  })

  it('opens Docs and Blog in a new tab from the header and footer', () => {
    const nav = buildSiteNav({ docsUrl: 'https://automaton.monster/docs', githubUrl: 'https://github.com/rzvdaniel/automaton' })
    expect(nav.find((item) => item.key === 'docs')?.external).toBe(true)
    expect(nav.find((item) => item.key === 'blog')?.external).toBe(true)
    expect(footer).toMatch(/publicAppConfig\.docsUrl" target="_blank" rel="noopener">Docs</)
    expect(footer).toMatch(/publicAppConfig\.blogUrl" target="_blank" rel="noopener">Blog</)
  })
})
