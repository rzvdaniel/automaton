<script setup lang="ts">
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import { publicAppConfig } from '@/config/publicAppConfig'
import { useSiteTheme } from '@/composables/useSiteTheme'
import '@/assets/site-b.css'

useSiteTheme()
const email = 'mailto:razvan.predescu@automaton.monster'
</script>

<template>
<div class="site b">
<BHeader />
<section class="band"><div class="wrap">
  <div class="head">
    <p class="eyebrow">Software developer · open to work</p>
    <h1>I build and run software people can host themselves.</h1>
    <p>I'm Razvan, and I built Automaton. I'm open to contract work or permanent roles.</p>
  </div>
  <div class="row"><a class="btn primary" :href="email">Email me →</a><a class="btn" href="https://github.com/rzvdaniel">GitHub</a></div>
</div></section>
<section class="band alt"><div class="wrap">
  <div class="head"><h2>What I can do for your team</h2></div>
  <div class="setup">
    <div class="step"><h3>Back end</h3><p>.NET APIs and background workers, with tests that run on every change.</p></div>
    <div class="step"><h3>Web interfaces</h3><p>Vue apps that make server work understandable.</p></div>
    <div class="step"><h3>Shipping and operations</h3><p>Docker on Linux, HTTPS, installers, upgrades, backups and restores.</p></div>
  </div>
</div></section>
<section class="band"><div class="wrap">
  <div class="head"><h2>Work you can check</h2></div>
  <div class="row">
    <a class="btn" :href="`${publicAppConfig.githubUrl}/blob/main/scripts/install-automaton.sh`">The one-command installer</a>
    <a class="btn" href="/docs/backup-restore">Backups and restore</a>
    <a class="btn" :href="publicAppConfig.githubUrl">Source code</a>
  </div>
</div></section>
<BFooter />
</div>
</template>
