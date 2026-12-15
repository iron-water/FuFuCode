# 旧仓库扫描与独立盲审（源码封存）

此目录仅供后续开发仓库拓扑与独立盲审时参考，不是可加载插件，不参与主线构建、打包或注册。原始版本：`77d240b80b2d0f64b371c12edf24cf5ae7bb9517`。

- `GraphProjectScanner.cs`、`GraphLiteralImports.cs`：来自 `src/FuFuCode.AutoDev/Graph/`，保留目录和文件来源、MSBuild 字面引用与 Dart 导入解析，不执行项目代码。扫描器所用的时间、路径键和哈希函数见原 `GraphStorage.cs:21–26`。
- `GraphProjectService.IndependentReview.cs` 与原 `Graph/Hosting/GraphIndependentVerification.cs`：保留作者版本、验收条件、审查策略及验证凭据的绑定，独立会话、模型检查和逐项裁决。旧执行器限制工具、创建独立会话的实现见原 `Graph/Hosting/GraphNativeExecutor.cs:102–146`，未保留运行器。
- `GraphArchiveContracts.cs`：只摘录上述代码相关的旧数据结构，来源为 `src/FuFuCode.App.Abstractions/Graph/{GraphContracts,GraphGatePolicy}.cs`。

旧 Graph 的存储、执行、强制门禁和交付流程均不在本目录中。源码仍引用这些已移除的依赖，不能单独构建；复用时应重新接入当前宿主。这里不包含用户数据，也不处理已有的 `auto-dev/` 目录。
