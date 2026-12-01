<script setup lang="ts">
export interface AppFact {
  label: string
  text?: string
  mono?: boolean
  href?: string
  hrefText?: string
}

defineProps<{
  facts: AppFact[]
}>()
</script>

<template>
  <div class="app-facts">
    <div v-for="fact in facts" :key="fact.label" class="app-fact">
      <span class="app-fact-label">{{ fact.label }}</span>
      <a
        v-if="fact.href"
        :href="fact.href"
        target="_blank"
        rel="noopener"
        class="app-fact-value link"
      >{{ fact.hrefText ?? fact.href }}</a>
      <span v-else class="app-fact-value" :class="{ mono: fact.mono }">{{ fact.text }}</span>
    </div>
  </div>
</template>

<style scoped>
.app-facts {
  border: 1px solid var(--line);
  border-radius: 18px;
  background: var(--card, var(--paper));
  padding: 8px 22px;
}
.app-fact {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  padding: 14px 0;
  font-size: 15px;
}
.app-fact + .app-fact {
  border-top: 1px solid var(--line);
}
.app-fact-label {
  color: var(--soft);
  flex: none;
}
.app-fact-value {
  font-weight: 500;
  text-align: right;
  overflow-wrap: anywhere;
}
.app-fact-value.mono {
  font: 400 13px var(--mono);
  align-self: center;
}
.app-fact-value.link {
  color: var(--brand-ink);
  text-decoration: none;
}
.app-fact-value.link:hover {
  color: var(--ink);
}
</style>
