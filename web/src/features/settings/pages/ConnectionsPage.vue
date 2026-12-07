<script setup lang="ts">
import AdminPage from '@/features/admin/components/AdminPage.vue'
import GitConnectionsSection from '../components/GitConnectionsSection.vue'
import ServiceConnectionsSection from '../components/ServiceConnectionsSection.vue'
</script>

<template>
  <AdminPage
    title="Connections"
    description="Connect services and Git providers so your agents can use them on your behalf. Tokens are stored encrypted on this server and never shown again."
  >
    <ServiceConnectionsSection />
    <GitConnectionsSection />
  </AdminPage>
</template>
