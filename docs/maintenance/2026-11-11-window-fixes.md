2026-11-11 浮窗边框、置顶与设置页统一

- 识别卡片、回答卡片和提问栏共用的 GlassWindow 移除 WS_THICKFRAME，并屏蔽系统非客户区绘制。保留原生边缘缩放，直接约束 WM_SIZING 的最小宽高，避免拖动时出现灰色粗框。
- 所有独立浮窗解除 WinForms 隐式隐藏 Owner；保留工具条和问题栏与所属预览的显式关系。结果卡片的布局和生命周期由预览管理，原生置顶状态独立。
- 用 Form.TopMost 统一状态，重建 HWND 后仍保持一致；预览置顶同步其工具条和问题栏。状态变更同步保留原输入窗口和输入控件，悬停显示工具条不抢输入焦点。
- 独立浮窗显式使用 WS_EX_TOOLWINDOW，避免解除隐藏 Owner 后多出任务栏或 Alt+Tab 项。
- 设置页采用同一白色/浅灰表面和灰色文字层级，减少黑色粗体。统一工具条、卡片、调色板、提问栏和设置页的悬停提示为白底、浅灰边框、灰色文字。
- 设置窗口默认置顶，避免被已置顶截图和卡片遮住。

验证：WindowBehaviorSmoke 的 33 项检查覆盖原生窗口样式、跨窗口置顶、重叠激活、焦点、重建句柄、缩放下限与生命周期；相关 8 个验证项目（包含布局、设置、OCR 生命周期、翻译、缩放和双屏选择）通过。当前结果在 tests/.artifacts/logs，设置页预览在 tests/.artifacts/visuals/settings.png。

另使用隔离的 WindowScenario 在真实桌面检查识别卡片拖动和缩放、回答卡片拖动、提问栏拖动、设置页拖动与页签切换；实际取消 A 卡片置顶后，B 卡片仍显示“取消置顶”。悬停提示已观察为浅色样式。测试使用虚构内容，没有上传屏幕内容或操作真实密钥。

修改前备份：.cache/backups/2026-11-11-before-window-fixes.zip。

平台行为核对：Windows 的置顶变更会影响其原生 Owner/owned 窗口，因此独立卡片不能共用隐式 Owner。参见 [Microsoft SetWindowPos 文档](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowpos)。
