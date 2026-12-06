# 缩放闪烁回归修复

后续反馈表明此补画方式仍未解决越界后的持续闪烁，已由 [统一合成路径](2026-11-12-layered-viewport.md) 替代。本页保留当时的修改与有限采样结果。

上一轮为保留完整大图尺寸而增加的普通窗口绘制路径，在缩放时先改变 HWND 尺寸，再计算和绘制新画面。Windows 会复制旧画面或暂时暴露未绘制区域。之前只验证最终像素的检查没有覆盖此过程。

修复将大图新尺寸和位置对应的可见画面提前计算完成，在 WM_WINDOWPOSCHANGED 中、WinForms 尺寸变化事件之前提交；缩放禁止系统复制旧窗口像素。首次进入大图路径时也先准备画面，再切换窗口样式。绘制期间的重入绘制与滚轮请求会合并延后，避免替换正在使用的缓冲区。

保留 10%–600% 范围、完整图像尺寸、点击比例还原 100%，以及可见区域缓冲区限制。

验证证据：

- 同一过程截图测试对比修改前归档：旧版 6 次大图缩放捕获 3 次错误画面，包括黑色和底层背景色，退出码 7。
- 修复版双屏小窗 16 帧，加上小窗起步和大图起步各 18 帧，共 52 次尺寸变化未捕获错误画面。
- RepaintSmoke、ZoomRangeSmoke、PaintCostSmoke、WindowBehaviorSmoke、PreviewLayoutSmoke、ZoomSmoke、ClippedScalerSmoke、PreviewLifecycleSmoke、TranslateSmoke 均通过。置顶顺序检查首次有一次失败，单独重跑通过；本轮没有修改卡片置顶逻辑。
- 性能检查最初一次发生原生进程异常退出；随后独立检查及整组检查均通过。保留此限制，不将过程截图等同于所有设备上永不闪烁的保证。

输出：`dev/AskEverywhere.exe`。原始日志在 `tests/.artifacts/logs/`；旧版对照日志为 `RepaintBaseline.stdout.txt`。修改前源码归档为 `.cache/backups/2026-11-12-before-zoom-flicker.zip`。
