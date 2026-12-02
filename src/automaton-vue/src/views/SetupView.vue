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
    <p class="eyebrow">How setup works</p>
    <h1>From a rented server to your first app.</h1>
    <p class="lede">You do the parts that need you: rent the server and point the domain. The installer does the rest in minutes. Prefer to delegate? A coding agent can follow the public guide for you — see <a href="/docs/work-with-ai">Work with AI</a>.</p>
    <div class="row"><RouterLink class="btn primary" to="/get-started">Get started</RouterLink></div>
  </div>
  <div class="mock">
    <h3 style="font-size:1.1rem;margin-bottom:10px">What you need</h3>
    <ul class="reqs">
      <li><span>Server</span><span>x86_64, Ubuntu or Debian 12</span></li>
      <li><span>Memory</span><span>4 GB recommended</span></li>
      <li><span>Free disk</span><span>10 GiB or more</span></li>
      <li><span>Domain</span><span>5 DNS-only records: api, studio, store, apps, *.apps</span></li>
      <li><span>Email</span><span>for certificate notices</span></li>
      <li><span>Open ports</span><span>80, 443, 5671</span></li>
      <li><span>Included</span><span>Docker, PostgreSQL, Traefik</span></li>
    </ul>
  </div>
</div></header>
<section class="band alt"><div class="wrap">
  <div class="head"><p class="eyebrow">The steps</p><h2>Who does what, and how long it took</h2><p>Times are from fresh-server test runs on 2 vCPU, 4 GB machines in November 2026. Server install to working server: 2-3 minutes in total.</p></div>
  <ol class="tl">
    <li><span class="when">10 min</span><span class="dot">1</span><div><h3>Rent a server <span class="who">you</span></h3><p>Any provider. About €7 a month for the size we test on.</p></div></li>
    <li><span class="when">5 min</span><span class="dot">2</span><div><h3>Point your domain <span class="who">you</span></h3><p>Add A records to the server's IP, DNS only (no proxy): api, studio, store, apps and *.apps under your domain. That is enough.</p></div></li>
    <li><span class="when">about 94 s</span><span class="dot">3</span><div><h3>Install Automaton <span class="who">installer</span></h3><p>Run the one-command installer with your domain and an email for certificate notices. It checks DNS, installs Docker, downloads a verified release and starts the stack.</p></div></li>
    <li><span class="when">under 1 min</span><span class="dot">4</span><div><h3>Create the administrator <span class="who">you</span></h3><p>Open the one-time setup link, valid once for 30 minutes: choose your password and sign in to Studio. If it expired, make another one from the server.</p></div></li>
    <li><span class="when">about 30 s</span><span class="dot">5</span><div><h3>Add a Runner <span class="who">Studio</span></h3><p>Add a Runner in Studio. It runs your apps, starting on the same machine.</p></div></li>
    <li><span class="when">minutes</span><span class="dot">6</span><div><h3>Install or deploy the first app <span class="who">CLI or agent</span></h3><p>Install an app from the catalog in one click, or deploy your own with the CLI. A coding agent can do either for you.</p></div></li>
    <li><span class="when">later</span><span class="dot">7</span><div><h3>Invite people and keep it fresh <span class="who">you</span></h3><p>Invite your team in Studio. Update the server when a new release is out: it backs up, updates and checks health — yourself, or with a coding agent.</p></div></li>
  </ol>
</div></section>
<section class="band"><div class="wrap final">
  <h2>Prefer to delegate?</h2>
  <p>Give a coding agent SSH access and point it at the agent guide. The installation guide has every command for when you type them yourself.</p>
  <div class="row" style="justify-content:center"><a class="btn" href="/docs/work-with-ai">Work with AI</a><a class="btn" :href="publicAppConfig.installUrl">Installation guide</a></div>
</div></section>
    </main>
    <BFinal />
    <BFooter />
  </div>
</template>
