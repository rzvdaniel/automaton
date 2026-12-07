<script setup lang="ts">
import { RouterLink } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import BFinal from '@/components/site/b/BFinal.vue'
import { publicAppConfig } from '@/config/publicAppConfig'
import { useSiteTheme } from '@/composables/useSiteTheme'
import '@/assets/site-b.css'

useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>

<header class="hero"><div class="wrap">
  <div>
    <p class="eyebrow">Open-source app platform · self-hosted</p>
    <h1>A small cloud of your own.</h1>
    <p class="lede">Run your team's apps, APIs and internal tools on a server you own, with automatic HTTPS, sign-in, secrets and nightly backups built in. Keep data in-house on a predictable VPS bill.</p>
    <div class="row">
      <RouterLink class="btn primary" to="/get-started">Install free in 2 min →</RouterLink>
      <a class="btn" :href="publicAppConfig.servicesUrl">Have it set up for you →</a>
    </div>
    <div class="trust"><span>Apache 2.0</span><span>Runs on a €10/mo VPS or on-prem</span><span>No vendor lock-in</span></div>
  </div>

  <div class="studio-preview" role="region" aria-label="Automaton Studio preview">
    <div class="sp-bar">
      <div class="sp-dots"><i /><i /><i /><span>studio.your-domain.eu</span></div>
      <span class="sp-pill ok"><i class="sp-dot" />eu-server-01 · Healthy</span>
    </div>
    <div class="sp-body">
      <div class="sp-head">
        <div>
          <span class="sp-kicker">Running apps</span>
          <strong>Team Cloud</strong>
        </div>
        <RouterLink class="sp-cta" to="/catalog">+ Install from catalog</RouterLink>
      </div>
      <div class="sp-list">
        <div class="sp-row">
          <div>
            <b>Client Portal API</b>
            <code>portal.your-domain.eu · HTTPS</code>
          </div>
          <div class="sp-tags"><span class="sp-tag">Team only</span><span class="sp-pill ok">Live</span></div>
        </div>
        <div class="sp-row">
          <div>
            <b>Internal Dashboard</b>
            <code>ops.your-domain.eu · HTTPS</code>
          </div>
          <div class="sp-tags"><span class="sp-tag">Private</span><span class="sp-pill ok">Live</span></div>
        </div>
        <div class="sp-row">
          <div>
            <b>Site Analytics</b>
            <code>stats.your-domain.eu · Catalog</code>
          </div>
          <div class="sp-tags"><span class="sp-tag">1-click</span><span class="sp-pill ok">Live</span></div>
        </div>
      </div>
      <div class="sp-stats">
        <div class="sp-stat"><span>Server cost</span><b>€14 / mo</b></div>
        <div class="sp-stat"><span>Last backup</span><b class="ok">03:00 OK</b></div>
        <div class="sp-stat"><span>TLS certs</span><b>Auto-renew</b></div>
      </div>
    </div>
  </div>
</div></header>

<section class="band alt"><div class="wrap">
  <div class="head">
    <p class="eyebrow">Two ways to start</p>
    <h2>Run it yourself for free, or have it set up and handed over.</h2>
    <p>Same open-source platform either way. No lock-in: you always own the server, domain and data.</p>
  </div>
  <div class="two-ways">
    <article class="way-card">
      <div class="way-top">
        <span class="way-badge">Open source · Apache 2.0</span>
        <strong class="way-price">Free</strong>
      </div>
      <h3>Self-Host Yourself</h3>
      <p class="soft">For developers and teams comfortable with Linux. Install on any Ubuntu or Debian VPS or office machine in two minutes.</p>
      <div class="chat"><b>One-command install</b>curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh<br>sudo bash install-automaton.sh --domain example.com --email me@example.com</div>
      <ul class="way-list">
        <li>Full Studio, CLI, Runners and open app catalog</li>
        <li>Automatic HTTPS, per-app secrets vault and nightly backups</li>
        <li>Works with coding agents via <code>llms.txt</code></li>
      </ul>
      <RouterLink class="btn" to="/get-started">Read the install guide →</RouterLink>
    </article>

    <article class="way-card way-card-accent">
      <div class="way-top">
        <span class="way-badge accent">By the creator of Automaton</span>
        <strong class="way-price accent">From €1,500 fixed</strong>
      </div>
      <h3>Migrate &amp; Handover</h3>
      <p class="soft">For small organizations and teams moving apps onto their own Linux server or VPS without hiring a DevOps engineer.</p>
      <ul class="way-list">
        <li><strong>Server &amp; HTTPS setup:</strong> Provision Automaton on a server you own (Hetzner, OVHcloud, Scaleway or on-premise).</li>
        <li><strong>Apps migrated:</strong> Up to 3 apps moved or installed from open catalogs, with team sign-in and backups configured.</li>
        <li><strong>Handover &amp; support:</strong> Walkthrough session plus 30 days of email support—zero recurring fees or lock-in.</li>
      </ul>
      <a class="btn primary" :href="publicAppConfig.servicesUrl">See Setup &amp; Pricing →</a>
    </article>
  </div>
</div></section>

<section class="band"><div class="wrap">
  <div class="head">
    <p class="eyebrow">Why Automaton</p>
    <h2>The simplicity of PaaS, at the price of a VPS.</h2>
    <p>No autoscaling or multi-region failover: built for small and medium workloads where predictable cost and data ownership matter.</p>
  </div>
  <div class="cmp-scroll"><table class="cmp">
    <thead><tr><th>What you need</th><th>Big Cloud / PaaS</th><th>Bare Linux VPS</th><th class="us">Automaton</th></tr></thead>
    <tbody>
      <tr><td>Monthly bill</td><td class="raw">Per-app and per-seat cloud bills</td><td class="raw">Fixed VPS + manual DevOps time</td><td class="us">Fixed VPS cost, no per-seat tax</td></tr>
      <tr><td>Address and HTTPS</td><td class="raw">Built in on paid tiers</td><td class="raw">DNS, proxy and certs wired by hand</td><td class="us">Every app gets automatic Let's Encrypt HTTPS</td></tr>
      <tr><td>Who can open it</td><td class="raw">Per-seat pricing tax</td><td class="raw">Public, or build auth per app</td><td class="us">Per app: private, signed-in team, or public</td></tr>
      <tr><td>Backups &amp; updates</td><td class="raw">Paid add-ons</td><td class="raw">If someone remembers</td><td class="us">Nightly backups and health-checked deploys</td></tr>
      <tr><td>Data location</td><td class="raw">US vendor terms</td><td class="raw">Your server</td><td class="us">Your EU server or office hardware</td></tr>
    </tbody>
  </table></div>
</div></section>

<section class="band alt"><div class="wrap">
  <div class="head"><p class="eyebrow">One platform</p><h2>Everything an app needs after it is built</h2></div>
  <div class="grid four">
    <div class="cap"><p class="eyebrow">01 · Any stack</p><h3>One <code>automaton.json</code></h3><p>Deploy Node, .NET, Python, Go or static sites from Git, CLI or AI coding agents.</p></div>
    <div class="cap"><p class="eyebrow">02 · Open catalog</p><h3>One-click tools</h3><p>Install analytics, monitoring, bookmarks and internal tools straight from GitHub catalogs.</p></div>
    <div class="cap"><p class="eyebrow">03 · Team control</p><h3>Private by default</h3><p>Invite people, group them into teams, manage per-app secrets and control access.</p></div>
    <div class="cap"><p class="eyebrow">04 · Recovery</p><h3>Backups &amp; safe updates</h3><p>Automated nightly backups, versioned updates and health-checked deploys built in.</p></div>
  </div>
  <div class="row" style="margin-top:24px">
    <RouterLink class="btn" to="/product">See the whole product →</RouterLink>
    <RouterLink class="btn" to="/catalog">Browse the catalog →</RouterLink>
  </div>
</div></section>

    </main>
    <BFinal />
    <BFooter />
  </div>
</template>
