<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { getSandbox, type SandboxView } from '../api'
import AdminPage from '../components/AdminPage.vue'

const status = ref<SandboxView | null>(null)

onMounted(async () => (status.value = await getSandbox()))

const line = (view: SandboxView) =>
  !view.configured
    ? "Not set up. Agents can't run commands or keep files until it is."
    : !view.reachable
      ? `Can't be reached: ${view.problem}`
      : view.imagePresent
        ? 'Connected.'
        : 'Connected, but the image agents run in is missing. Build it as the sandbox user (see the README).'
</script>

<template>
  <AdminPage title="Sandbox" description="Where agents run commands and keep files.">
    <template v-if="status">
      <p data-status>{{ line(status) }}</p>
      <p v-for="(warning, i) in status.warnings" :key="i" data-warning>{{ warning }}</p>
    </template>
  </AdminPage>
</template>
