<script setup lang="ts">
import { ref, watch } from 'vue'

const props = defineProps<{
  screenshots: string[]
  name: string
}>()

const selected = ref(0)
watch(
  () => props.screenshots,
  () => { selected.value = 0 },
)
</script>

<template>
  <section v-if="screenshots.length" aria-label="Screenshots" class="app-gallery">
    <div class="wrap">
      <img
        :src="screenshots[selected]"
        :alt="`${name}: screenshot ${selected + 1}`"
        class="app-gallery-main"
      />
      <div v-if="screenshots.length > 1" class="app-gallery-thumbs">
        <button
          v-for="(shot, i) in screenshots"
          :key="shot"
          type="button"
          class="app-gallery-thumb"
          :class="{ on: i === selected }"
          :aria-label="`Screenshot ${i + 1}${i === selected ? ', selected' : ''}`"
          :aria-pressed="i === selected"
          @click="selected = i"
        >
          <img :src="shot" :alt="`${name} screenshot ${i + 1}`" loading="lazy" />
        </button>
      </div>
    </div>
  </section>
</template>

<style scoped>
.app-gallery {
  background: var(--panel);
  border-block: 1px solid var(--line);
}
.app-gallery .wrap {
  max-width: 1160px;
  margin: 0 auto;
  padding: 32px max(16px, env(safe-area-inset-left, 0px));
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.app-gallery-main {
  display: block;
  width: 100%;
  aspect-ratio: 16 / 8;
  object-fit: cover;
  border-radius: 16px;
  border: 1px solid var(--line);
  background: var(--line);
}
.app-gallery-thumbs {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 14px;
}
.app-gallery-thumb {
  padding: 0;
  border: 0;
  background: none;
  cursor: pointer;
  border-radius: 10px;
}
.app-gallery-thumb img {
  display: block;
  width: 100%;
  aspect-ratio: 16 / 9;
  object-fit: cover;
  border-radius: 10px;
  border: 1px solid var(--line);
  background: var(--line);
}
.app-gallery-thumb.on img {
  outline: 3px solid var(--signal);
  outline-offset: 2px;
}
@media (max-width: 640px) {
  .app-gallery-main {
    aspect-ratio: 16 / 10;
  }
}
</style>
