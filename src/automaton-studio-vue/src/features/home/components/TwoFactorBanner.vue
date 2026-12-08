<script setup lang="ts">
import { RouterLink } from 'vue-router'
import Button from 'primevue/button'

defineProps<{ isAdmin: boolean }>()
defineEmits<{ dismiss: [] }>()
</script>

<template>
  <article class="need" data-testid="two-factor-banner">
    <div class="need__text">
      <p class="need__title">Protect your account with two-factor</p>
      <p v-if="isAdmin" class="need__detail" data-testid="two-factor-banner-admin">
        Your account can restore, deploy and delete, so a stolen password would cost more.
      </p>
    </div>
    <div class="need__actions">
      <RouterLink to="/settings#account" custom v-slot="{ href }">
        <a :href="href" data-testid="two-factor-banner-setup"><Button label="Set up" size="small" class="btn-ink" as="span" /></a>
      </RouterLink>
      <Button label="Dismiss" size="small" text severity="secondary" data-testid="two-factor-banner-dismiss" @click="$emit('dismiss')" />
    </div>
  </article>
</template>
