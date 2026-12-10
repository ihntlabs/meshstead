<script setup lang="ts">
import { Monitor, Moon, Sun } from '@lucide/vue'
import { type ColorMode, type ThemeId, useTheme } from '@/shared/lib/theme'
import {
  DropdownMenuGroup,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
} from '@/shared/ui/dropdown-menu'

/** The appearance and theme choices, as radio groups inside the account menu. The menu stays open so choices can be compared. */
const { colorMode, colorModes, setColorMode, theme, themes, setTheme } = useTheme()

const modeIcons = {
  system: Monitor,
  light: Sun,
  dark: Moon,
} as const
</script>

<template>
  <DropdownMenuGroup>
    <DropdownMenuLabel id="appearance-menu-label">Appearance</DropdownMenuLabel>
    <DropdownMenuRadioGroup :model-value="colorMode" aria-labelledby="appearance-menu-label" @update:model-value="(mode) => setColorMode(mode as ColorMode)">
      <DropdownMenuRadioItem v-for="m in colorModes" :key="m.id" :value="m.id" class="min-h-9 gap-2.5 pointer-coarse:min-h-11" @select.prevent>
        <component :is="modeIcons[m.id]" class="size-4 text-muted-foreground" aria-hidden="true" />
        <span class="font-medium">{{ m.label }}</span>
      </DropdownMenuRadioItem>
    </DropdownMenuRadioGroup>
  </DropdownMenuGroup>
  <DropdownMenuSeparator />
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
