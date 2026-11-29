# Sakana Launcher

## Review guidelines

- 用简体中文审查当前 PR。只报告变更引入或放大的缺陷，标注相关变更行，写清触发条件、用户影响和修法。合并重复发现，跳过纯风格意见。
- 优先检查安装或启动失败、数据丢失、凭据泄露、更新失败和明显的界面回归。

## 开发与验证

- 沿用现有分层和服务。改动设置或存储时兼顾首次启动和旧配置，保留用户选择及存档，检查取消、中断和重试。
- 用 `AppLanguageService` 本地化动态提示，保留占位参数、实例名和原始日志。用实际窗口验证改动涉及的主题、导航和语言切换。
- 保留 Microsoft 登录的 `state` 校验、PKCE 和诊断脱敏。校验外部整合包的解包路径和大小，由用户明确配置启动钩子与自定义 JVM 参数。Forge 和 NeoForge 安装器须通过可信校验后才执行。
- 在 Windows 11 使用 `global.json` 指定的 SDK，按改动范围运行以下检查，并说明未验证的场景。

```powershell
dotnet build src/Sakana.App/Sakana.App.csproj -c Debug -p:Platform=x64 -r win-x64
dotnet run --project tests/Sakana.Tests/Sakana.Tests.csproj -c Release --nologo
```

- 版本号按 `Directory.Build.props` 的 `YY.Cycle.Patch`。发版前核对 x64 和 ARM64 的更新通道与包校验值。发布标签或公开 Release 前须经维护者确认。
