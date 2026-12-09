<script setup lang="ts">
import { useId } from 'vue'
import { Button } from '@/shared/ui/button'
import { FieldLabel } from '@/shared/ui/field'
import { Textarea } from '@/shared/ui/textarea'

defineProps<{
  open: boolean
  error: string | null
}>()

const emit = defineEmits<{
  close: []
  apply: []
}>()

const snippet = defineModel<string>('snippet', { required: true })
const inputId = useId()
</script>

<template>
  <div v-if="open" class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3.5">
    <FieldLabel :for="inputId">Paste <code class="font-mono">mcpServers</code> JSON (from Claude Desktop or README)</FieldLabel>
    <Textarea
      :id="inputId"
      v-model="snippet"
      rows="4"
      class="font-mono text-xs"
      :placeholder="'{&quot;mcpServers&quot;:{&quot;playwright&quot;:{&quot;command&quot;:&quot;npx&quot;,&quot;args&quot;:[&quot;-y&quot;,&quot;@playwright/mcp@latest&quot;]}}}'"
      data-mcp-json-input
    />
    <p v-if="error" role="alert" class="text-xs font-medium text-destructive" data-mcp-json-error>
      {{ error }}
    </p>
    <div class="flex justify-end gap-2">
      <Button type="button" size="sm" variant="outline" @click="emit('close')">Cancel</Button>
      <Button type="button" size="sm" data-mcp-json-apply @click="emit('apply')">Import fields</Button>
    </div>
  </div>
</template>
