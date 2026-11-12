<script setup lang="ts">
import { type ThemeId, useTheme } from '@/shared/lib/theme'
import { DropdownMenuGroup, DropdownMenuLabel, DropdownMenuRadioGroup, DropdownMenuRadioItem } from '@/shared/ui/dropdown-menu'

/** The theme choice, as a radio group inside the account menu. The choice stays open so it can be compared. */
const { theme, themes, setTheme } = useTheme()
</script>

<template>
  <DropdownMenuGroup>
    <DropdownMenuLabel id="theme-menu-label">Theme</DropdownMenuLabel>
    <DropdownMenuRadioGroup :model-value="theme" aria-labelledby="theme-menu-label" @update:model-value="(id) => setTheme(id as ThemeId)">
      <DropdownMenuRadioItem v-for="t in themes" :key="t.id" :value="t.id" class="min-h-9 gap-2.5 pointer-coarse:min-h-11" @select.prevent>
        <!-- A swatch drawn with that theme's own tokens. -->
        <span :data-theme="t.id" class="theme-swatch" aria-hidden="true"><i /><i /></span>
        <span class="flex flex-col leading-tight">
          <span class="font-semibold">{{ t.label }}</span>
          <span class="text-xs text-muted-foreground">{{ t.hint }}</span>
        </span>
      </DropdownMenuRadioItem>
    </DropdownMenuRadioGroup>
  </DropdownMenuGroup>
</template>

<style scoped>
.theme-swatch {
  display: inline-flex;
  flex: none;
  align-items: center;
  justify-content: center;
  gap: 0.1875rem;
  width: 1.75rem;
  height: 1.75rem;
  border-radius: 50%;
  border: 1px solid var(--input);
  background: var(--background);
}
.theme-swatch i {
  width: 0.5rem;
  height: 0.5rem;
  border-radius: 50%;
  background: var(--primary);
}
.theme-swatch i + i { background: var(--hearth); }
</style>
