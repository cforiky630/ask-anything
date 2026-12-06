# 提示框、撤销图标与完整贴图缩放

本轮修复：

- 提示框应用真实 HWND 圆角区域，去除原生矩形边框和类阴影，避免只绘制圆角但外围仍留矩形。统一使用简短标签，如“翻译”“提问”“复制”。
- 撤销图标改为连续的回转箭头。
- 贴图初始保留原始像素尺寸；滚轮范围为 10%–600%，工具条显示百分比，点击比例或 Ctrl+0 还原 100%。窗口保持完整缩放尺寸，拖动可查看屏幕外的图像。
- 超过虚拟桌面的图像使用可见区域缓冲区，保留整体采样坐标。小图继续使用分层窗口合成。滚轮连续事件合并，避免每个事件重复分配和绘制。
- 比例文字通过 GDI+ 绘制，保证分层窗口的透明度和坐标变换正确。大图重复粘贴的错位规则不再把位置推到负向屏幕外。

验证：

- 12 项检查通过：WindowBehaviorSmoke、PreviewLifecycleSmoke、PreviewLayoutSmoke、ZoomSmoke、ZoomRangeSmoke、ClippedScalerSmoke、TooltipShapeSmoke、RepaintSmoke、PaintCostSmoke、TranslateSmoke、OverlaySmoke、VisualPreview。
- 4K 图片放大至 600% 的窗口为 23040×12960，拖动不缩框，四角移入可见区域后颜色采样均正确，缓冲区像素数不超过虚拟桌面。
- 分块最近邻和双线性采样比较 3598 个像素；百分比直接检查最终透明画面中的文字像素；提示框检查原生区域、边框和阴影。
- 实际桌面检查了翻译悬停标签、撤销箭头、工具条百分比和滚轮放大。窗口场景仅使用本地示例内容与隔离设置。
- 本机 PaintCostSmoke 测得连续 20 次滚轮事件约 36 毫秒；这是测试夹具测量，不代表所有机器的响应时间。

输出为 `dev/AskEverywhere.exe`。测试数据、日志及预览仍在 `tests/.artifacts/`；没有写入正式用户设置。原有 OverlayGhostSmoke 的提示条残影问题未在本轮处理，默认完整套件仍如实报告其结果。

本轮修改前归档：`.cache/backups/2026-11-11-before-tooltip-zoom.zip`。
