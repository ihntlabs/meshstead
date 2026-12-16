<script setup lang="ts">
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'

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
      autocorrect="off"
      autocapitalize="none"
      spellcheck="false"
      placeholder="https://memory.example.com"
      @input="emit('change')"
    />
  </Field>

  <Field>
    <FieldLabel for="ext-memory-key">API key</FieldLabel>
    <SecretInput
      id="ext-memory-key"
      v-model="apiKey"
      autocomplete="off"
      :placeholder="keyPlaceholder || 'Optional bearer token'"
      @input="emit('change')"
    />
    <FieldDescription v-if="apiKeySet">
      Leave blank to keep the currently saved key.
    </FieldDescription>
  </Field>
</template>
