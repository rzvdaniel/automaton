import fs from 'node:fs'
import path from 'node:path'
import { defineConfig } from 'vitepress'

const isDev = process.env.NODE_ENV !== 'production'
const siteOrigin = isDev ? 'http://localhost:5174' : 'https://automaton.monster'

export default defineConfig({
  srcDir: '.',
  base: '/docs/',
  title: 'Automaton Monster',
  description: 'Documentation for building, deploying, and publishing apps with Automaton Monster.',
  lang: 'en-US',
  cleanUrls: true,
  outDir: '../dist/docs',
  // The "Copy for AI" button fetches each page's Markdown source from the published docs.
  buildEnd(siteConfig) {
    for (const file of fs.readdirSync(siteConfig.srcDir, { recursive: true, encoding: 'utf8' })) {
      if (!file.endsWith('.md') || file.split(path.sep).some((part) => part.startsWith('.') || part === 'node_modules')) continue
      const target = path.join(siteConfig.outDir, file)
      fs.mkdirSync(path.dirname(target), { recursive: true })
      fs.copyFileSync(path.join(siteConfig.srcDir, file), target)
    }
  },
  sitemap: {
    hostname: 'https://automaton.monster/docs',
  },
  head: [
    ['link', { rel: 'icon', href: '/favicon.ico' }],
    ['meta', { name: 'theme-color', content: '#06C46F' }],
  ],
  themeConfig: {
    logo: '/logo.svg',
    nav: [
      { text: 'Apps', link: `${siteOrigin}/apps` },
      { text: 'Docs', link: '/' },
      { text: 'CLI', link: `${siteOrigin}/cli` },
      { text: 'Open source', link: `${siteOrigin}/pricing` },
    ],
    socialLinks: [{ icon: 'github', link: 'https://github.com/rzvdaniel/automaton' }],
    search: {
      provider: 'local',
    },
    sidebar: [
      {
        text: 'Start here',
        items: [
          { text: 'What is Automaton', link: '/what-is-automaton' },
          { text: 'Install Automaton', link: '/install' },
          { text: 'First steps', link: '/first-steps' },
          { text: 'Set up email', link: '/email' },
          { text: 'A tour of Studio', link: '/studio-tour' },
          { text: 'Build an app', link: '/build-an-app' },
          { text: 'CLI recipes', link: '/cli' },
          { text: 'Work with AI', link: '/work-with-ai' },
          { text: 'When something goes wrong', link: '/when-something-goes-wrong' },
        ],
      },
      {
        text: 'Reference',
        items: [
          { text: 'Back up and restore', link: '/backup-restore' },
          { text: 'Security overview', link: '/security' },
          { text: 'Company sign-in with Google', link: '/company-sign-in' },
        ],
      },
    ],
    footer: {
      message: 'Automaton Monster public docs',
      copyright: 'Copyright © 2026 Automaton',
    },
    outline: {
      level: [2, 3],
    },
  },
})
