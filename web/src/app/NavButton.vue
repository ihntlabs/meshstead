<script setup lang="ts">
import { Menu } from '@lucide/vue'
import { inject } from 'vue'
import { Button } from '@/shared/ui/button'
import { openNavKey } from './nav'

/** Phones only: opens the drawer with rooms, settings and the account menu. */
const openNav = inject(openNavKey, null)
</script>

<template>
  <Button v-if="openNav" variant="ghost" size="icon" class="rounded-pill lg:hidden" aria-label="Open the menu" aria-haspopup="dialog" @click="openNav()">
    <Menu />
  </Button>
</template>
