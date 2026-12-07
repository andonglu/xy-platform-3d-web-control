import { defineConfig } from 'vite';

export default defineConfig({
  // 相对路径: 支持被设备管理器托管在 /device/ 子路径下 (绝对路径 /assets 会 404)
  base: './',
  server: {
    port: 5174,
    open: true,
  },
});
