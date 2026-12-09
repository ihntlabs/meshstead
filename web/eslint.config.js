import js from '@eslint/js'
import pluginVue from 'eslint-plugin-vue'
import tseslint from 'typescript-eslint'

export default tseslint.config(
  {
    ignores: ['dist/**', 'node_modules/**', 'playwright-report/**', 'test-results/**', 'public/**'],
  },
  js.configs.recommended,
  ...tseslint.configs.recommended,
  ...pluginVue.configs['flat/recommended'],
  {
    files: ['**/*.vue'],
    languageOptions: {
      parserOptions: {
        parser: tseslint.parser,
      },
    },
  },
  {
    rules: {
      // TypeScript handles undefined globals across DOM / Vite / Node / Vitest.
      'no-undef': 'off',
      // Shadcn-vue and single-word utility/page components exist in this repo.
      'vue/multi-word-component-names': 'off',
      // Formatting rules are not enforced by a separate formatter in this repo.
      'vue/max-attributes-per-line': 'off',
      'vue/singleline-html-element-content-newline': 'off',
      'vue/html-self-closing': 'off',
      'vue/html-closing-bracket-newline': 'off',
      'vue/html-indent': 'off',
      'vue/attributes-order': 'off',
      'vue/first-attribute-linebreak': 'off',
      'vue/multiline-html-element-content-newline': 'off',
      'vue/require-default-prop': 'off',
      // Enforce Vue 3 <script setup> and reactivity hygiene.
      'vue/component-api-style': ['error', ['script-setup']],
      'vue/block-lang': ['error', { script: { lang: 'ts' } }],
      'vue/define-macros-order': ['warn', { order: ['defineOptions', 'defineProps', 'defineEmits', 'defineModel', 'defineSlots'] }],
      'vue/no-unused-refs': 'error',
      'vue/no-v-html': 'warn',
      '@typescript-eslint/no-unused-vars': ['error', { argsIgnorePattern: '^_', varsIgnorePattern: '^_' }],
    },
  },
  // Pre-existing baseline items drained in M4-M7; downgraded to warn only on those specific files.
  {
    files: ['src/features/chat/components/Composer.vue', 'src/features/knowledge/components/DocumentViewerModal.vue'],
    rules: {
      'no-useless-escape': 'warn',
    },
  },
  {
    files: ['src/features/chat/components/SubagentRunCard.vue'],
    rules: {
      'vue/return-in-computed-property': 'warn',
    },
  },
  {
    files: ['src/features/chat/lib/approvalArguments.ts'],
    rules: {
      // Strips ASCII control characters intentionally during argument formatting.
      'no-control-regex': 'off',
    },
  },
  {
    files: ['tests/UsagePage.spec.ts'],
    rules: {
      'no-useless-assignment': 'warn',
    },
  },
  {
    files: ['tests/Voice.spec.ts'],
    rules: {
      '@typescript-eslint/no-this-alias': 'warn',
    },
  },
  {
    files: ['tests/chatStore.spec.ts'],
    rules: {
      'prefer-const': 'warn',
    },
  },
)
