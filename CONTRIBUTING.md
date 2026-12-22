# 贡献指南

感谢你关注 MVoxel。这是一个个人主导的体素编辑器项目，欢迎通过 Issue 和 Pull Request 参与改进。

## 反馈问题

提交 Issue 前先搜索是否已有相同问题。反馈时请附上：

- 操作系统版本、显卡型号与驱动版本
- MVoxel 版本号（程序“帮助 → 关于”中查看）
- 复现步骤、预期结果与实际结果
- 相关日志请查看绿色包旁的 `MVoxelData/Logs/log` 与 `MVoxelData/Logs/old_log`，提交前删除隐私信息
- 能说明问题的截图或最小项目文件

涉及崩溃的问题，请把日志与 `.dmp` 文件一并附上。

## 提交代码

1. Fork 仓库并从 `main` 创建分支，分支名说明改动范围，例如 `fix/vox-import-offset`
2. 只改与当前问题相关的文件，不要顺手格式化无关代码
3. 保持现有代码风格：文件内使用中文注释，命名与结构跟随所在模块
4. 本地构建通过后再提交：

```powershell
dotnet build .\MVoxel.sln --no-restore --configuration Release -m:1
```

5. 提交信息用中文说明改动内容与原因，一次提交只做一件事
6. Pull Request 描述里写清改动点、影响范围和验证方式

功能行为最终由项目所有者实际运行验收，构建通过不等于功能验收通过。

## 不要提交的内容

- 个人项目、示例作品与渲染截图
- `bin`、`obj`、`artifacts` 等构建产物
- 用户配置、缓存、日志、崩溃转储
- 编辑器生成的临时文件与备份文件

这些路径已在 `.gitignore` 中排除，提交前请用 `git status` 确认改动范围。

## 许可证

提交的代码将以本项目使用的 [MIT 许可证](LICENSE) 授权。提交前请确认你有权贡献这些代码；引入第三方代码或资源时，请在 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 中补充来源与许可证信息。
