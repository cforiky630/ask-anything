测试文件与运行方式

- `smoke/`：功能 smoke test 和设置迁移回归。
- `tools/VisualPreview.cs`：使用实际工具条、调色板绘制路径输出预览图。
- `tools/WindowScenario.cs`：用示例内容打开多预览、识别卡片、回答卡片、提问栏与设置页，供实际拖动检查；不读取用户设置或调用在线接口。为兼容桌面检查工具，其测试窗口会临时出现在窗口清单中，正式程序仍不进入任务栏。
- `tools/IsolatedDesktopRunner.cs`：在不可见的独立 Windows 桌面启动每个测试进程，从不切换桌面；创建隔离桌面失败即中止。
- `audit/AuditProbe.cs`：2026-11-11 审查使用的历史探针，针对当时实现保留，不属于当前通过/失败判定。
- `.artifacts/`：运行时依赖、编译结果、日志、测试数据和截图，可重新生成，不进入发布目录。

默认测试在隔离桌面运行，不会在当前屏幕显示测试窗口，也不发送键鼠输入。创建桌面需要当前进程具备相应 Windows 权限；失败时不会退回当前桌面。截图、焦点、系统剪贴板及全局热键相关检查不进入默认集合，显式指定这些项目也会拦截，只有明确接受桌面干扰后使用 `-Interactive` 才会启动。

当前默认集合共 22 项（在原有 20 项基础上新增 `AuditFixRegressionSmoke` 与 `MemoryOptimizationSmoke`）。问答和云翻译测试使用虚拟凭证、内存模拟接口和本机 TCP 回环连接。真实账户的鉴权、权限和端到端延迟需单独验证。

`AuditFixRegressionSmoke` 验证 x64 PE 与 `.NET Framework 4.8` 目标框架、`VisualBlockDetector` 与空白图 OCR 不误加载 Tesseract、`TickCount` 回绕安全闲置释放、`TermMasker` 词条与边界保护、>512 token 长文分片翻译、阿里云分段/错误映射、`MarkdownView` / `TextCard` 渲染安全边界、`FrameBuffer` 释放清理、预览关闭后脱离卡片独立提问，以及 `AppPreferences` 部分字段损坏容错与取色格式持久化。

`MemoryOptimizationSmoke` 在隔离进程内验证 `--worker` 子进程命名管道按需启停 OCR/翻译、父进程零加载推理原生 DLL、跨进程 `CancellationToken` 实时取消、闲置回收自动终止子进程、`MaxBatchChunk = 8` 与紧凑词表、混合长短句活跃行动态压缩对齐，以及 `FrameBuffer` / `SelectionForm` 零拷贝去重。

`TranslationFeedbackSmoke` 使用真实 WinForms UI 同步上下文和计时器验证原版 380ms 缓慢失焦与轻微呼吸曲线、非文字像素不变、动画不重新缩放整图、放大和越过屏幕边界后重建局部缓存，以及结束时停止计时器并释放缓存。单帧计时包含缓存混合与原生提交，固定夹具不能代替用户实际桌面的流畅度确认。不读取当前屏幕，不调用模型或云端。

`tools/CloudConnectionProbe.cs` 是显式诊断工具，不进入默认集合。它读取当前用户的已有配置，对真实阿里云账户发出一条公开短句请求；不使用本地降级，只输出配置状态、HTTP/业务码、RequestId、耗时与成功状态，不输出凭证或用户文字。应仅在明确需要真实接口诊断时手动编译运行。设置页的“测试”按钮也直接发送短句，绕过翻译缓存与本地降级。

`CloudTranslationSmoke` 检查官方 RPC 签名向量、HTTPS POST 参数、唯一 nonce、长文本分段、术语保护、批内去重、缓存、并发上限、响应大小边界、网络/超时/鉴权/业务错误、失败降级与主动取消，并通过模拟云接口跑完整图片译文绘制路径。本机 TCP 测试在响应正文中途暂停，检查 6 秒超时后的本地回退、用户取消、连接关闭和并发名额释放。

`StreamSmoke` 从识别卡提交问题并检查出站请求正文，覆盖只发送选段、勾选“附带全文”、整卡提问和关闭来源卡后的发送范围。它还检查从局部译文提问后，预览仍能取回完整原文。

`CloudModeUiSmoke` 检查凭证加密往返、遮蔽与设置分栏、默认本地、右键翻译切换模式、左键执行、无额外按钮占位、悬停提示更新、繁忙时禁止切换、跨窗口独立性、切换时保留译文和尺寸、显式还原后清理旧模式缓存、缺少凭证时先开设置，以及配置云翻译不加载本地模型。它使用实际绘制代码生成 `.artifacts/visuals/cloud-controls.png`、`cloud-settings.png` 和 `cloud-card.png`；这些是不可见桌面的控件绘制预览，不能替代用户实际桌面的观感确认。

`RapidInteractionSmoke` 使用隔离桌面上的 HWND 消息（包括原生双击消息）验证横条、图标按钮、设置按钮/开关/标题和结果卡连续点击逐次执行，并验证 Enter/Space 激活。它检查翻译模式切换不误弹预览菜单，其他位置的菜单仍可用；20 次纯模式切换复用原图帧；设置连点推迟磁盘写入且关闭时保存最后状态；12 次撤销逐次生效，不整屏失效，所有标注工具和跨选区边缘的局部重绘像素与完整重绘一致。测试只读取应用内存画布，不截图、不发全局输入。耗时仅代表固定夹具，动作计时与像素回读比较计时分开记录。

在项目根目录执行默认检查：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run.ps1
```

在 PowerShell 中选择检查项目：

```powershell
.\tests\run.ps1 -Names @('LayeredViewportSmoke','ZoomRangeSmoke','ClippedScalerSmoke','PaintCostSmoke')
.\tests\run.ps1 -Names @('RenderQualitySmoke','TranslationSafetySmoke','TranslateSmoke')
.\tests\run.ps1 -SkipBuild -Names @('VisualPreview')
.\tests\run.ps1 -Names @('SettingsMigrationSmoke','SettingsSmoke','TranslateSmoke')
```

`OverlaySmoke` 需要双屏。`CardSmoke`、`MarkdownSmoke` 会覆盖系统剪贴板，`RegionProbe` 依赖鼠标下的外部窗口，`LiveAskSmoke` 会访问真实接口，因此不进入默认列表；显式指定名称才会运行。

`OverlayGhostSmoke` 是上轮审查已确认的底部提示条残影回归，当前仍可能返回 3；本次没有修改该绘制逻辑。它属于需显式开启的交互检查，未计入当前隔离检查的通过数。

所有由 runner 启动的进程设置 `ASK_EVERYWHERE_DATA_DIR` 为各自的 `.artifacts/settings/<测试名>`。配置迁移测试另建独立夹具，覆盖 AES/旧 DPAPI 迁移、数据目录优先、损坏文件、失败写入和跨程序目录更新。测试不读取真实密钥。

`WindowBehaviorSmoke` 检查真实 HWND 样式、原生与托管置顶状态、跨预览/卡片的独立性、重叠卡片激活顺序、句柄重建、输入焦点、无边框缩放最小尺寸，以及分离后的生命周期。

`LayeredViewportSmoke` 验证 108 次跨屏幕边缘、缩回和拖动中的真实 HWND 样式、可见区域尺寸、图像取样、句柄稳定性及完全移出后的恢复。`ZoomRangeSmoke` 覆盖 4K 图像完整逻辑尺寸、10%–600% 边界、百分比实际像素、点击比例还原、拖动坐标和四角取样；原生窗口仅承载可见区域，不能再用其尺寸替代完整图像尺寸。`ClippedScalerSmoke` 检查最近邻和双线性采样的 3598 个像素。

`RenderQualitySmoke` 检查面积降采样、非整数放大不混色、比例吸附、不变画面和屏幕内移动复用、译文尺寸扩展与底部像素、还原原图。`TranslationSafetySmoke` 使用真实离线模型检查批内去重、界面读状态和清理不等待推理锁、排队取消和原生解码取消，并用错误的 decoder 会话注入真实推理故障，确认错误被上报且没有写入缓存；最后检查完整文本贴图翻译和还原。

`PaintCostSmoke` 分别记录新比例的 `zoom_ms` 和复用缓存的 `cached_refresh_ms`，不能用缓存重绘耗时代替新画面缩放耗时。取消计时是在固定测试夹具上的观测，单次 ONNX Run 结束后才检查取消，不代表可以随时中断底层算子。

`RepaintSmoke` 和 `TooltipShapeSmoke` 保留为交互诊断，需要真实当前桌面截图。此前 52 次尺寸变化截图通过仍未发现用户反馈的持续闪烁，不能将这些采样视为实际显示永不闪烁的证明。本轮遵从不干扰屏幕的要求，没有运行这些交互诊断。

结果：`.artifacts/logs/results.json` 及各项目 stdout/stderr。
图标预览：`.artifacts/visuals/toolbar-palette.png`；设置窗口预览：`.artifacts/visuals/settings.png`。
历史审查原始日志和截图位于 `docs/reviews/2026-11-11/`，不会被新测试覆盖。
