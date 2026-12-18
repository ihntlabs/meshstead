<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import AdminPage from '../components/AdminPage.vue'
import DecisionClassifierCard from '../components/DecisionClassifierCard.vue'
import EmbeddingsCard from '../components/EmbeddingsCard.vue'
import GifCard from '../components/GifCard.vue'
import ImageGenCard from '../components/ImageGenCard.vue'
import SearchCard from '../components/SearchCard.vue'
import VoiceCard from '../components/VoiceCard.vue'

const ExternalMemoryCard = defineAsyncComponent(() => import('../components/ExternalMemoryCard.vue'))
const MemoryReconciliationCard = defineAsyncComponent(() => import('../components/MemoryReconciliationCard.vue'))
</script>

<template>
  <AdminPage
    title="Capabilities"
    description="Organization-wide web search, voice, image generation, semantic embeddings, and external memory providers."
  >
    <div class="flex flex-col gap-3">
      <SearchCard />
      <GifCard />
      <VoiceCard />
      <ImageGenCard />
      <DecisionClassifierCard />
    </div>
    <section class="flex flex-col gap-3 pt-2" aria-labelledby="capabilities-memory-heading">
      <div class="flex flex-col gap-1">
        <h2 id="capabilities-memory-heading" class="font-serif text-lg font-semibold tracking-[-0.01em]">
          Memory &amp; external providers
        </h2>
        <p class="text-sm text-muted-foreground">
          Configure semantic embeddings, external memory providers, and scheduled memory maintenance.
        </p>
      </div>
      <EmbeddingsCard id="embeddings" />
      <ExternalMemoryCard />
      <MemoryReconciliationCard />
    </section>
  </AdminPage>
</template>
