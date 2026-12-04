## 变更内容

<!-- 简要说明这个 PR 做了什么、为什么 -->

## 关联 Issue

<!-- Closes #123 -->

## 验证方式

- [ ] `dotnet build StartupManager.slnx -c Release`
- [ ] `dotnet run --project src/StartupManager.Tests/StartupManager.Tests.csproj -c Release`
- [ ] 涉及启动项/注册表时，已在真实 Windows 环境手动验证读写与回滚

## 风险与回滚

<!-- 是否修改注册表、服务、计划任务？失败后如何恢复？ -->