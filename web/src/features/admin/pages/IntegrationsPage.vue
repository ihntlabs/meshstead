<script setup lang="ts">
import { provide } from 'vue'
import AdminPage from '../components/AdminPage.vue'
import McpServersSection from '../components/McpServersSection.vue'
import PluginsSection from '../components/PluginsSection.vue'
import { integrationsKey, useIntegrations } from '../composables/useIntegrations'

const integrations = useIntegrations()
provide(integrationsKey, integrations)
</script>

<template>
  <AdminPage
    title="Integrations"
    description="Manage built-in plugins and MCP tool servers (remote HTTP or sandboxed commands) across your organization."
  >
    <PluginsSection
      :plugins="integrations.plugins.value"
      :pending="integrations.pluginsPending.value"
      :error="integrations.pluginError.value"
      :load-error="integrations.pluginsLoadError.value"
      :toggling="integrations.isTogglingPlugin.value"
      @toggle="integrations.runTogglePlugin"
    />

    <McpServersSection />
  </AdminPage>
</template>
