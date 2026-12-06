# 越界后持续闪烁：统一合成路径

用户进一步确认：屏幕内缩放正常，超过屏幕后闪烁，恢复到屏幕内仍闪烁。此前 GDI 大图降级路径是单向状态；上轮提前补画虽然通过有限的过程截图，仍没有解决实际显示中的问题。

本轮移除 CapturePreviewForm 的 GDI 降级、窗口样式切换和单独调整原生窗口尺寸的路径。完整图像的位置和尺寸保存在 ImageBounds 中，原生分层窗口只承载与虚拟桌面相交的可见部分。每帧通过 UpdateLayeredWindow 同时提交像素、位置和尺寸；跨出屏幕、移回、放大和缩小始终使用同一方法。拖动、鼠标锚点、比例还原、复制后粘贴定位使用完整图像坐标。

10%–600% 范围及全图内容保留。4K 图片的 600% 逻辑尺寸仍为 23040×12960；不分配这个尺寸的整帧缓冲区，也不设置阻止查看其余部分的最大图片边框。

按用户要求，本轮没有在当前桌面显示缩放测试、抓取当前屏幕或发送键鼠输入。增加 IsolatedDesktopRunner，通过 CreateDesktop 和 CreateProcess 的 lpDesktop 在不可见桌面运行测试，从不调用 SwitchDesktop；隔离失败即中止。默认 runner 改为隔离模式，需当前桌面、截图、剪贴板或焦点的检查必须显式开启交互模式。

隔离验证：

- LayeredViewportSmoke：108 帧，1728 个图像采样点，越界及缩回过程中样式变化 0、句柄重建 0；检查完全移出后的恢复。
- ZoomRangeSmoke：4K 全图、边界比例、实际百分比文字、四角取样、拖动与点击比例还原通过。
- ClippedScalerSmoke、PaintCostSmoke、PreviewLifecycleSmoke、TranslateSmoke、VisualPreview 通过。
- 检查在独立桌面完成，证明了 HWND 样式、几何、合成调用成功和内存画面的正确性；没有用用户当前桌面进行最终可见闪烁验证。

输出为 dev/AskEverywhere.exe。源码修改前归档：.cache/backups/2026-11-12-before-layered-viewport.zip。日志位于 tests/.artifacts/logs/，结果包含 Desktop=Isolated，避免与此前交互检查混淆。
