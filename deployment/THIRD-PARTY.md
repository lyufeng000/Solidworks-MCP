# 第三方组件与分发内容

此目录保留分发所用依赖的 NuGet 元数据、原始第三方声明及许可证文本。组件版本、来源和版权声明逐项列于 `dependencies.json`。

| 组件 | 声明来源 |
|---|---|
| Microsoft.Extensions.* | 各包 `.nuspec` 中的 MIT 声明与版权信息，`Microsoft-MIT.txt` 及各包原始第三方通知 |
| ModelContextProtocol / ModelContextProtocol.Core 2.3.1 | NuGet 标注 Apache-2.0；同时保留该包源码提交的完整 `ModelContextProtocol-LICENSE.txt`，包括历史 MIT 贡献与重授权过渡说明 |
| 可选 .NET 私有运行时 | `../runtime/LICENSE.txt`、`../runtime/ThirdPartyNotices.txt` 及运行时内部原始文件 |

未包含任何 SOLIDWORKS 程序、Interop DLL、许可证或用户模板；接收电脑使用自己的合法安装。未包含测试专用的 Python/OCP 依赖。

本部署层不替项目作者选择开源许可证。项目自身的对外授权条款由作者决定；第三方声明不授予项目代码额外权限。保留这些原始声明后再分发，不要将 .NET 或 MCP SDK 视为自有实现。

许可证来源：Microsoft 的本机 .NET `LICENSE.txt`（MIT）；Apache Software Foundation 的 `https://www.apache.org/licenses/LICENSE-2.0.txt`（Apache-2.0）；MCP 包元数据对应提交 `61420937cbef3eab895cafc8a89418811fb71f54` 的 [完整原始声明](https://github.com/modelcontextprotocol/csharp-sdk/blob/61420937cbef3eab895cafc8a89418811fb71f54/LICENSE)。
