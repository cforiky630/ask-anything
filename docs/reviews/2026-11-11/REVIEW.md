Ask Everywhere 系统审查记录 · 2026-11-11

后续变更说明：本报告记录设置和图标改动前的审查基线。随后已将配置迁移至用户目录、以 DPAPI 保存新密钥（问题 2 已处理），并整理文件和测试目录。其他条目保留原始复现记录。

本轮确认 12 项问题：4 项 P1、7 项 P2、1 项 P3。P1 表示优先处理的隐私、内容正确性或明显交互阻塞；P2 表示特定流程下功能失效、结果不完整或资源行为偏差；P3 表示较低影响的视觉一致性问题。

审查对象是当前工作区源码及由其生成的隔离构建。审查当时未修改业务源码和真实设置。历史报告及日志现归档于 docs/reviews/2026-11-11，探针在 tests/audit，测试运行目录在 tests/.artifacts。

**验证范围和结论依据**

- `build.ps1 -OutputDirectory .audit\runtime` 构建成功；原生翻译桥使用仓库随附 DLL，未重新编译 C++。
- 运行 17 个现有 smoke test：16 个退出码 0，`OverlayGhostSmoke` 退出码 3。完整清单见 [existing-results.json](F:/Project/ask-everywhere/docs/reviews/2026-11-11/logs/existing-results.json)。
- 新增 [AuditProbe.cs](F:/Project/ask-everywhere/tests/audit/AuditProbe.cs)，分别验证标注、分离卡片、原文状态、选择会话、密钥保护、流式传输、翻译锁、长代码、术语保护、残影和 OCR 回收。探针退出码 0 仅表示探针执行完成；其中输出记录的是已复现缺陷，不代表产品检查通过。
- 原始证据见 [AuditProbe.stdout.txt](F:/Project/ask-everywhere/docs/reviews/2026-11-11/logs/AuditProbe.stdout.txt)，源码快照哈希见 [source-sha256.json](F:/Project/ask-everywhere/docs/reviews/2026-11-11/source-sha256.json)。
- 流式取消同时使用内存替身和真实 localhost HTTP/TCP 连接验证。没有使用真实 API 密钥，没有向 DeepSeek 上传图片或发起付费请求。
- 双屏选择及跨屏窗口布局的现有测试通过。没有穷举所有 DPI、Windows 版本、显卡环境或开展 OCR/翻译质量基准测试。
- 未运行 `CardSmoke`、`MarkdownSmoke`（会覆盖系统剪贴板）、`RegionProbe`（依赖鼠标下的外部窗口）和 `LiveAskSmoke`（真实接口请求）。卡片和 Markdown 路径另有局部定向验证。

**1. [P1] 方向键微调选区会删除全部标注，包括马赛克**

位置：[Program.cs:1187](F:/Project/ask-everywhere/src/Program.cs:1187)、[Program.cs:1565](F:/Project/ask-everywhere/src/Program.cs:1565)。

复现：选择矩形 → 绘制马赛克 → 按右方向键。探针记录 `before=1 after=0`，选区仅从 X=100 移至 X=101。Shift+方向键使用相同调用路径。

原因：方向键通过 `ApplySelection` 移动；该方法同时承担创建新选区的职责，直接清空 `annotations`。鼠标拖动使用另一条路径，移动时会保留标注，因此两种移动方式不一致。

影响：标注无提示丢失；如果用户继续复制、保存或提交截图，消失的马赛克不再遮挡敏感内容。

建议：为同一选区的平移保留相对坐标标注；仅在创建新选区或明确约定的重置操作中清空。回归验证应比较方向键前后的导出像素及标注数量。

**2. [P1] API 密钥使用程序内固定 AES 密钥保存，可脱离当前 Windows 用户解密**

位置：[AppSettings.cs:18](F:/Project/ask-everywhere/src/AppSettings.cs:18)、[AppSettings.cs:179](F:/Project/ask-everywhere/src/AppSettings.cs:179)。

复现：用 `Seal` 加密虚构字符串；另一段代码仅使用源码中的常量密钥和密文前 16 字节 IV，成功恢复原字符串，日志 `recovered_from_public_literal=True`。没有读取真实设置。

原因：所有安装共用 `PortableKey`；随机 IV 无法改变解密密钥公开这一事实。DPAPI 只用于读取旧格式，新写入统一为 `v2:` AES 格式。配置实际存于 EXE 所在目录，README 第 51 行仍宣称 LocalAppData + 当前用户 DPAPI。

影响与前提：持有 settings.json 和公开程序/源码的人能解密 API Key；这不需要原 Windows 用户的 DPAPI 凭据。分享便携目录或备份目录时尤其容易同时带出密文。此问题不意味着外部人员能够直接远程读取该文件。

建议：默认使用当前用户凭据保护；如果必须跨机器携带密钥，应提供用户密码保护的显式导出方式。同步更新存储位置和保护方式的说明。

**3. [P1] 翻译去重会破坏已恢复的文件名、标识符及重复数字**

位置：[LocalTranslator.cs:204](F:/Project/ask-everywhere/src/LocalTranslator.cs:204)、[LocalTranslator.cs:249](F:/Project/ask-everywhere/src/LocalTranslator.cs:249)、[LocalTranslator.cs:788](F:/Project/ask-everywhere/src/LocalTranslator.cs:788)。

真实模型复现输入：`Open foofoo.txt and keep account_id_id unchanged.`

本机输出：`打开 foo.txt,保持 account_id 不变。`

直接调用译后处理还得到 `20202020 → 20`。

原因：`TermMasker.Restore` 已恢复术语后，上层再次执行 `CleanChineseOutput`；其中 `(.{N})\1+` 不区分模型重复和合法重复，删除文件名和标识符中的实际字符。

影响：违背“术语保持原样”的核心承诺；复制译文中的路径、变量名、版本或编号可能得到错误结果。图上翻译同样调用该后处理。

建议：把可能改变字符的纠错限制在未恢复术语的模型输出中，且避免无条件删除合法重复。增加文件名、snake_case、重复数字和中文合法叠词的逐字回归检查。

**4. [P1] 模型回收与状态读取会在界面线程等待整个翻译批次，造成秒级无响应**

位置：[Program.cs:136](F:/Project/ask-everywhere/src/Program.cs:136)、[Program.cs:151](F:/Project/ask-everywhere/src/Program.cs:151)、[Program.cs:278](F:/Project/ask-everywhere/src/Program.cs:278)、[LocalTranslator.cs:122](F:/Project/ask-everywhere/src/LocalTranslator.cs:122)、[LocalTranslator.cs:140](F:/Project/ask-everywhere/src/LocalTranslator.cs:140)、[LocalTranslator.cs:814](F:/Project/ask-everywhere/src/LocalTranslator.cs:814)。

复现：后台翻译 32 行不同句子；在翻译持有 `syncRoot` 时，由 UI 线程执行与闲置定时器相同的 `TrimIfIdle` 调用。最近一次实测同步阻塞 4567 ms，重复运行约 4.5–4.6 秒。

原因：推理全过程占用 `syncRoot`，UI Timer 上的回收和 `IsLoaded` 属性也同步获取同一把锁。回收方法必须先等到推理结束，才能检查其实尚未闲置。Paddle 回收也有同步锁等待的同类路径。

影响：若 30 秒扫描恰逢翻译，界面无法处理消息；翻译时打开另一个预览，也可能在 `IsLoaded` 阻塞。后台运行推理未能保证主界面响应。

建议：界面线程不等待推理锁；繁忙时跳过回收，或把回收调度到工作线程。状态读取应与正在执行的推理解耦。用 UI 心跳/定时器延迟验证实际响应性。

**5. [P2] 分离的识别卡片在原截图关闭后，点击提问会访问已释放窗口**

位置：[CapturePreviewForm.cs:830](F:/Project/ask-everywhere/src/CapturePreviewForm.cs:830)、[CapturePreviewForm.cs:887](F:/Project/ask-everywhere/src/CapturePreviewForm.cs:887)、[ResultCard.cs:85](F:/Project/ask-everywhere/src/ResultCard.cs:85)、[QuestionBar.cs:98](F:/Project/ask-everywhere/src/QuestionBar.cs:98)。

复现：提取文字 → 分离卡片 → 关闭截图 → 点击卡片提问。卡片仍存活，点击路径抛出 `ObjectDisposedException`，对象名 `CapturePreviewForm`。

原因：分离只解除窗体 Owner；提问回调仍捕获原预览，并试图把新问题栏显示为已释放预览的子窗口。按钮回调没有异常处理。

影响：可见的提问功能失效，错误进入 WinForms 未处理 UI 异常路径。未将其断言为所有环境都会终止进程。

建议：让分离卡片的文本问答由独立存活的上下文承载；最小修复也应保证按钮不会调用已经销毁的预览。

**6. [P2] 针对翻译后的文字提问，会把原文缓存覆盖成译文**

位置：[CapturePreviewForm.cs:894](F:/Project/ask-everywhere/src/CapturePreviewForm.cs:894)、[CapturePreviewForm.cs:948](F:/Project/ask-everywhere/src/CapturePreviewForm.cs:948)、[CapturePreviewForm.cs:1124](F:/Project/ask-everywhere/src/CapturePreviewForm.cs:1124)。

复现：原始文字 `The original English text.` → 识别卡片切到译文 → 点击针对文字提问 → 再次提取/查看原始文字。`SourceText` 和新提取卡片都变成 `原始英文的译文`。探针用 `SetTranslatedResult` 设置翻译状态，以隔离模型随机性；实际卡片翻译也会更新同一 `ResultText` 属性。

原因：`extractedContext` 同时表示不可变原始文本、OCR 缓存和当前提问上下文。打开文本问答会将卡片当前内容写回它；之后提取流程优先直接使用该字段。

影响：截图重新提取可能返回译文，文本贴图的“原始文本”复制入口也会受该缓存污染。

建议：原始贴入文本/OCR 结果保持独立，提问上下文单独保存，不反向覆盖源数据。

**7. [P2] 收到 HTTP 响应头后，流读取不受取消和设定超时约束**

位置：[DeepSeekClient.cs:169](F:/Project/ask-everywhere/src/DeepSeekClient.cs:169)、[DeepSeekClient.cs:185](F:/Project/ask-everywhere/src/DeepSeekClient.cs:185)。

真实本地 HTTP 复现：服务器发送 200 和 SSE 响应头后保持连接、不发送后续数据。测试把 HttpClient 超时缩短为 300 ms，并显式取消请求；取消后 700 ms 任务仍未完成。直到测试主动关闭服务端连接，读取才以 IOException 退出。内存替身也复现相同行为。

原因：`ResponseHeadersRead` 之后使用无 CancellationToken 的 `StreamReader.ReadLineAsync`，没有在 token 取消时中断底层流。外层 120/150 秒 deadline 的取消也落在同一缺口。

影响：取消/关闭卡片不保证终止连接和等待；连接半开时请求可一直悬挂。错误响应的 `ReadAsStringAsync` 也没有显式读取取消约束。

建议：为响应体的读取建立真正的中断机制，取消时释放/中止底层流，并覆盖“只有响应头”“半行 SSE”“停止发送”“错误响应体停滞”等分支。

**8. [P2] SSE 提前结束会把半截答案作为成功结果**

位置：[DeepSeekClient.cs:186](F:/Project/ask-everywhere/src/DeepSeekClient.cs:186)、[DeepSeekClient.cs:193](F:/Project/ask-everywhere/src/DeepSeekClient.cs:193)、[DeepSeekClient.cs:199](F:/Project/ask-everywhere/src/DeepSeekClient.cs:199)。

复现：提供一个 content delta，随后 EOF；不发送正常完成事件或 `[DONE]`。任务仍 `RanToCompletion`，答案为 `Only half an answer`。

原因：`line == null` 与正常终止使用同一个 break；没有记录是否收到结束原因/结束标记，`ReadDelta` 也只提取 content。

影响：网络截断被当作完整回答，UI 清掉状态提示，用户无法知道内容不完整。

建议：保留已收到文本，同时区分正常结束、服务端长度限制、连接中断和损坏事件。正常完成与不完整结果应有不同状态。

**9. [P2] 旧遮罩关闭回调会取消快速开启的新截图会话**

位置：[Program.cs:204](F:/Project/ask-everywhere/src/Program.cs:204)、[Program.cs:297](F:/Project/ask-everywhere/src/Program.cs:297)、[Program.cs:1745](F:/Project/ask-everywhere/src/Program.cs:1745)。

复现：开启选择 → 结束选择 → 在旧遮罩 120 ms 淡出完成前再次开启选择 → 处理窗口消息。新会话原有 2 个遮罩，旧遮罩淡出后新遮罩数变成 0，`selecting=False`。

原因：`EndSelection` 提前将全局 `selecting` 置 false；旧窗体随后 `FormClosed` 无条件再次调用操作当前全局集合的 `EndSelection`。回调没有绑定选择会话身份。

影响：快速 Esc 后 F1、或打开预览后立即再次截图，新遮罩可能一闪即逝。

建议：只允许当前会话窗体结束当前选择；旧会话的关闭及后台 UIA/视觉探测回调都应检查相应会话身份。

**10. [P2] 贴出的长代码行在生成位图时永久截断**

位置：[TextCard.cs:98](F:/Project/ask-everywhere/src/TextCard.cs:98)、[TextCard.cs:153](F:/Project/ask-everywhere/src/TextCard.cs:153)、[TextCard.cs:208](F:/Project/ask-everywhere/src/TextCard.cs:208)。

复现：贴入包含 200 个 W 的 fenced JavaScript 行和末尾 `END_MARKER`。位图宽 752 px，所需文本宽约 1539 px；末尾标记完全不在图中。已查看 [audit-long-code.png](F:/Project/ask-everywhere/docs/reviews/2026-11-11/screenshots/audit-long-code.png)。

原因：卡片宽度被限制在 720 DIP 加边距，代码行却使用 NoWrap 从单一点直接绘制，没有水平滚动或续行处理。

影响：预览、保存图片都缺少右半截代码；后续缩放只能放大已截断位图，无法找回缺失内容。内存中的原始文本仍存在，未断言原始字符串也被删除。

建议：绘制时为长代码行计算续行/完整内容区域，或改为有水平访问能力的文本视图；验证末尾哨兵既能显示，也进入导出图。

**11. [P2] Tesseract 引擎没有闲置回收，自动候选识别也能把它长期留在托盘进程**

位置：[OcrEngine.cs:32](F:/Project/ask-everywhere/src/OcrEngine.cs:32)、[VisualBlockDetector.cs:26](F:/Project/ask-everywhere/src/VisualBlockDetector.cs:26)、[Program.cs:151](F:/Project/ask-everywhere/src/Program.cs:151)。

复现：运行本地视觉候选检测加载 Tesseract，然后把回收检查使用的时间推进 180 秒，执行生产代码调用的两个 TrimIfIdle。Tesseract 仍为同一对象，`same_engine_after_180s_idle_sweep=True`。

原因：定时回收仅覆盖 LocalTranslator 和 PaddleOcr；Tesseract 静态 `engine` 没有释放路径。自动细分候选的 `VisualBlockDetector` 就能加载它，不需要用户明确点击提取文字。

影响：特定应用窗口上使用截图后，本地 OCR 模型长期驻留，不符合 README 的闲置回收/裸托盘占用预期。本轮未量化其独立驻留内存大小。

建议：把 Tesseract 纳入同样的活动计时和安全回收机制，且不在 UI 线程等待正在识别的工作。

**12. [P3] 鼠标离开选择遮罩时，底部提示条留下旧像素**

位置：[Program.cs:1055](F:/Project/ask-everywhere/src/Program.cs:1055)、[Program.cs:1849](F:/Project/ask-everywhere/src/Program.cs:1849)、[Program.cs:2007](F:/Project/ask-everywhere/src/Program.cs:2007)。

复现：悬停候选框后触发 MouseLeave，比较增量绘制与全量重绘。现有测试 `OverlayGhostSmoke` 返回 3；额外截图比对确认 9022 个差异像素，全部位于底部提示条区域 `(16,376,353,26)`。

原因：候选框变空时的更新未统一处理提示条脏区；`DrawChrome` 在选框为空时提前返回，增量和全量路径最终显示不一致。

影响：底部提示条可保留到下一次全量刷新。这次失败不是大面积选框边缘残影。

证据：[刷新前](F:/Project/ask-everywhere/docs/reviews/2026-11-11/screenshots/audit-ghost-before.png)、[完整刷新后](F:/Project/ask-everywhere/docs/reviews/2026-11-11/screenshots/audit-ghost-after.png)、[差异图](F:/Project/ask-everywhere/docs/reviews/2026-11-11/screenshots/audit-ghost-diff.png)。

建议：把提示条的状态和脏区更新与选框几何解耦，保证鼠标离开等状态的全量和增量绘制一致。

**外部契约核对**

核对当日 [DeepSeek 官方 Vision 文档](https://api-docs.deepseek.com/guides/vision/) 与 [Chat Completions 参数文档](https://api-docs.deepseek.com/api/create-chat-completion/)，当前 `deepseek-flash` 支持 `image_url` 及 base64 图片输入。因此没有把模型名或图片块格式列为缺陷。该核对不代表本轮验证了真实账号的额度、权限、延迟或模型回答质量。

**修复顺序**

先处理 1–4：标注保留、密钥保护、术语完整性和 UI 阻塞。随后修复卡片/源数据生命周期、流式取消与完整性、截图会话隔离，再处理显示和模型回收问题。

**重新执行**

当前测试入口和隔离运行方式见 tests/README.md。tests/audit/AuditProbe.cs 是针对审查基线的历史探针，不作为新版通过/失败判定。此目录保存原始日志和截图，避免被当前测试覆盖。
