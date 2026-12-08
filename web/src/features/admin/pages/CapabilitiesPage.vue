<script setup lang="ts">
import AdminPage from '../components/AdminPage.vue'
import EmbeddingsCard from '../components/EmbeddingsCard.vue'
import ImageGenCard from '../components/ImageGenCard.vue'
import SearchCard from '../components/SearchCard.vue'
import GifCard from '../components/GifCard.vue'
import VoiceCard from '../components/VoiceCard.vue'
</script>

<template>
  <AdminPage
    title="Capabilities"
    description="Organization-wide web search, voice, image generation, and semantic embeddings."
  >
    <SearchCard />
    <GifCard />
    <VoiceCard />
    <ImageGenCard />
    <EmbeddingsCard id="embeddings" />
  </AdminPage>
</template>
