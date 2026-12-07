<script setup lang="ts">
import { RouterLink } from 'vue-router'
import { publicAppConfig } from '@/config/publicAppConfig'
</script>

<template>
<section class="band alt"><div class="wrap final">
  <p class="eyebrow">Open source · Apache 2.0</p>
  <h2>Own the place where your apps live.</h2>
  <p>Install Automaton on your own server in two minutes, or have it set up and talk to its creator about setting it up for you.</p>
  <div class="row" style="justify-content:center"><RouterLink class="btn primary" to="/get-started">Get started free</RouterLink><a class="btn" :href="publicAppConfig.servicesUrl">Migrate &amp; Handover →</a><RouterLink class="btn" to="/live">Live apps</RouterLink></div>
</div></section>
</template>
