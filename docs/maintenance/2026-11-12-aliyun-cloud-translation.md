# 阿里云通用翻译与翻译按钮

新截图默认本地英译中。右键现有翻译按钮切换本地/云端，左键或 Ctrl+T 执行；云模式在原图标右上角显示小闪电，并使用淡金底色，不增加横条和结果卡的按钮数量。提示同时说明当前方式和右键切换。切换方式本身不发请求，忙碌时禁止切换。

结果卡继承创建时截图的模式，之后独立切换；新截图不记忆云模式。切换时恢复原图/原文，清理该窗口的译文缓存，避免把本地结果当成云结果。云失败会提示并降级本地，主动取消不降级；降级结果还原后允许重新尝试云端。

设置增加“云翻译”页，沿用现有自动保存。AccessKey ID 和 Secret 均默认遮蔽，使用现有 Windows 用户 DPAPI 存储，不写明文到设置。配置状态只代表已填写/保存；不表示真实鉴权已验证。缺少凭证时先引导到设置，不先启动 OCR 或模型。只发送识别/粘贴/卡片文字，不上传截图。建议用户配置仅有翻译权限的 RAM 凭证。

`TranslationRun` 只负责单次翻译的选择与失败降级，复用 `LocalTranslator` 的文本分段、术语和图片排版。`AliyunTranslationClient` 使用 Framework 自带 HttpClient/HMAC，不引入 SDK、后台服务或新本地模型。删除了打开截图时的离线翻译模型预热，保留按需加载与空闲释放。

固定 HTTPS 杭州端点、TranslateGeneral 2018-10-12、Scene=general、英文到中文；签名 POST，禁止重定向，不显示服务端原始错误消息。单请求最多 5,000 UTF-16 字符，避开代理对和术语标记边界；最多两路并发，请求开始间隔至少 25ms。单次请求 6s、整个批次 15s，无自动重试。云缓存独立于本地，内存最多 512 项、262,144 个译文字符，不持久化文字。每月免费额度由阿里云账户共享，软件不显示推算的剩余额度。

默认 18 项回归均在不可见独立桌面执行。云测试使用内存 HttpMessageHandler、虚拟凭证及官方 RPC 签名向量，检查请求、失败、缓存、取消、加密、交互与完整图片排版；不调用真实账户。控件绘制预览保存在 tests/.artifacts/visuals。没有运行截图/输入/焦点类交互诊断，没有切换用户桌面。真实阿里云鉴权、账户开通和端到端速度尚未验证，需要用户在设置中填写自己的凭证。

本次源文件回滚归档：`.cache/backups/2026-11-12-before-aliyun-cloud-translation.zip`。

官方依据：

- [TranslateGeneral API](https://help.aliyun.com/zh/machine-translation/developer-reference/api-alimt-2018-10-12-translategeneral)
- [通用版计费](https://help.aliyun.com/en/machine-translation/product-overview/pricing-of-machine-translation-general-purpose-edition)
- [RPC 签名机制](https://help.aliyun.com/en/cmn/developer-reference/signature-mechanism)
- [官方签名示例](https://help.aliyun.com/en/kms/key-management-service/request-signatures-3)
