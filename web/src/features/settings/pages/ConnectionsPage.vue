<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query'
import { onMounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { keys } from '@/shared/query/keys'
import GitConnectionsSection from '../components/GitConnectionsSection.vue'
import McpConnectionsSection from '../components/McpConnectionsSection.vue'
import ServiceConnectionsSection from '../components/ServiceConnectionsSection.vue'

const route = useRoute()
const router = useRouter()
const queryClient = useQueryClient()

onMounted(async () => {
  const connected = typeof route.query.oauth_connected === 'string' ? route.query.oauth_connected : null
  const oauthErr = typeof route.query.oauth_error === 'string' ? route.query.oauth_error : null
  if (!connected && !oauthErr) return
  if (connected) {
    toast.success('Connected account via OAuth.')
    await queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  } else if (oauthErr) {
    toast.error(`OAuth connection failed (${oauthErr}).`)
  }
  const nextQuery = { ...route.query }
  delete nextQuery.oauth_connected
  delete nextQuery.oauth_error
  await router.replace({ query: nextQuery })
})
</script>

<template>
  <AdminPage
    title="Connections"
    description="Connect services, MCP servers, and Git providers so your agents can use them on your behalf. Tokens are stored encrypted on this server and never shown again."
  >
    <ServiceConnectionsSection />
    <McpConnectionsSection />
    <GitConnectionsSection />
  </AdminPage>
</template>
