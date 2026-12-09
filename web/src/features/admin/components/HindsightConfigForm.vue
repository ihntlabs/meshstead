<script setup lang="ts">
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'

defineProps<{
  keyPlaceholder: string
  apiKeySet?: boolean
}>()

const emit = defineEmits<{
  change: []
}>()

const baseUrl = defineModel<string>('baseUrl', { required: true })
const apiKey = defineModel<string>('apiKey', { required: true })
</script>

<template>
  <Field>
    <FieldLabel for="ext-memory-url">Base URL</FieldLabel>
    <Input
      id="ext-memory-url"
      v-model="baseUrl"
      type="url"
      placeholder="https://memory.example.com"
      @input="emit('change')"
    />
  </Field>

  <Field>
    <FieldLabel for="ext-memory-key">API key</FieldLabel>
    <Input
      id="ext-memory-key"
      v-model="apiKey"
      type="password"
      autocomplete="off"
      :placeholder="keyPlaceholder || 'Optional bearer token'"
      @input="emit('change')"
    />
    <FieldDescription v-if="apiKeySet">
      Leave blank to keep the currently saved key.
    </FieldDescription>
  </Field>
</template>
