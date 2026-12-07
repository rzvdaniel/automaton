<script setup lang="ts">
import { RouterLink } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import BFinal from '@/components/site/b/BFinal.vue'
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
      <RouterLink class="btn primary" to="/get-started">Install free →</RouterLink>
    </div>
    <div class="trust"><span>Apache 2.0</span><span>Runs on a small VPS or on-prem</span><span>No vendor lock-in</span></div>
  </div>

  <div class="studio-preview" role="region" aria-label="Example of apps in Automaton Studio">
    <div class="sp-bar">
      <div class="sp-dots"><i /><i /><i /><span>studio.your-domain.eu</span></div>
      <span class="sp-pill ok"><i class="sp-dot" />eu-server-01 · Healthy</span>
    </div>
    <div class="sp-body">
      <div class="sp-head">
        <div>
          <span class="sp-kicker">Example · Running apps</span>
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
            <b>Website Monitor</b>
            <code>monitor.your-domain.eu · Catalog</code>
          </div>
          <div class="sp-tags"><span class="sp-tag">1-click</span><span class="sp-pill ok">Live</span></div>
        </div>
      </div>
      <div class="sp-stats">
        <div class="sp-stat"><span>Last backup</span><b class="ok">03:00 OK</b></div>
        <div class="sp-stat"><span>TLS certs</span><b>Auto-renew</b></div>
      </div>
    </div>
  </div>
</div></header>

<section class="band alt"><div class="wrap">
  <div class="head"><p class="eyebrow">Setup</p><h2>Two minutes on a Linux server.</h2><p>Rent a small Linux server, point a domain at it, and run the one-command installer. A working server took 2-3 minutes in test runs. Prefer to delegate? A coding agent can follow the public guide for you.</p></div>
  <div class="setup">
    <div class="step"><h3>Rent a server and a domain</h3><p>Any x86_64 Ubuntu or Debian machine with 4 GB of memory. About €7 a month at common providers.</p></div>
    <div class="step"><h3>Run the installer</h3><p>One command with your domain and an email for certificates. It prints a setup link when it is done.</p><div class="chat"><b>Terminal</b>curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh<br>sudo bash install-automaton.sh --domain example.com --email me@example.com</div></div>
    <div class="step"><h3>Install your first app</h3><p>Open Studio, install an app from the catalog in one click, and invite your people. Each app gets its own address.</p></div>
  </div>
  <p style="margin-top:24px"><RouterLink class="btn" to="/how-setup-works">How setup works, step by step →</RouterLink></p>
</div></section>
<section class="band"><div class="wrap">
  <div class="head">
    <p class="eyebrow">Why Automaton</p>
    <h2>More than a bare server.</h2>
    <p>No autoscaling or multi-region failover: built for small and medium workloads where predictable cost and data ownership matter.</p>
  </div>
  <div class="cmp-scroll"><table class="cmp">
    <thead><tr><th>What you need</th><th>Bare Linux VPS</th><th class="us">Automaton</th></tr></thead>
    <tbody>
      <tr><td>Monthly cost</td><td class="raw">Fixed VPS + manual DevOps time</td><td class="us">Your server bill, no per-seat fee</td></tr>
      <tr><td>Address and HTTPS</td><td class="raw">DNS, proxy and certs wired by hand</td><td class="us">Every app gets automatic Let's Encrypt HTTPS</td></tr>
      <tr><td>Who can open it</td><td class="raw">Public, or build auth per app</td><td class="us">Per app: private, signed-in team, or public</td></tr>
      <tr><td>Backups &amp; updates</td><td class="raw">If someone remembers</td><td class="us">Nightly backups and health-checked deploys</td></tr>
    </tbody>
  </table></div>
</div></section>

<section class="band alt"><div class="wrap">
  <div class="head"><p class="eyebrow">One platform</p><h2>Everything an app needs after it is built</h2></div>
  <div class="grid four">
    <div class="cap"><p class="eyebrow">01 · Any stack</p><h3>One <code>automaton.json</code></h3><p>Deploy Node, .NET, Python, Go or static sites from Git, CLI or AI coding agents.</p></div>
    <div class="cap"><p class="eyebrow">02 · Open catalog</p><h3>One-click tools</h3><p>Install a blog, website monitoring, polls and server tools straight from GitHub catalogs.</p></div>
    <div class="cap"><p class="eyebrow">03 · Team control</p><h3>Private by default</h3><p>Invite people, group them into teams, manage per-app secrets and control access.</p></div>
    <div class="cap"><p class="eyebrow">04 · Recovery</p><h3>Backups &amp; safe updates</h3><p>Automated nightly backups, versioned updates and health-checked deploys built in.</p></div>
  </div>
  <div class="row" style="margin-top:24px">
    <RouterLink class="btn" to="/product">See the whole product →</RouterLink>
    <RouterLink class="btn" to="/catalog">Browse the catalog →</RouterLink>
  </div>
</div></section>

<section id="preview" class="band"><div class="wrap">
  <div class="head"><p class="eyebrow">Preview</p><h2>What preview means</h2><p>Automaton works and runs real apps. Things may still change between releases, so back up your data and tell us what breaks.</p></div>
</div></section>
    </main>
    <BFinal />
    <BFooter />
  </div>
</template>
