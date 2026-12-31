# Nps2FAPro — 2FA 快捷登录上岛（基于 ShiguangMeng/Nps2FA 修改）

> 本仓库 Fork 自原作者 [ShiguangMeng/Nps2FA](https://github.com/ShiguangMeng/Nps2FA)，在保留原有本地 DPAPI + AES-GCM 加密密钥库格式完全兼容的前提下，做了以下自用增强，并更改独立插件标识（`com.angledad.nps2fapro` / `Nps2FAPro.dll`）以避免被插件市场更新覆盖：
> - **收起态极简显示**：灵动岛收起态仅居中显示一个紧凑绿色盾牌（`29px`），隐藏别名、验证码与进度条；
> - **密码加密存储**：每条记录新增可选登录密码字段，随 2FA 密钥一起经 AES-GCM 加密存于本地 `2fa.vault`（不写日志、通知不露明文、写入剪贴板时自动排除 `Win+V` 历史与云同步）；
> - **一键三连顺序粘贴**：详情页每行新增「三连」按钮，点击后在登录页连按三次 `Ctrl+V` 自动依次粘贴 **邮箱 → 密码 → 实时现算的 2FA 验证码**（支持 `Esc` / `Ctrl+C` / 60 秒自动退出）；
> - **批量解析导入**：配置窗口支持单行或多行粘贴 `邮箱----密码----2FA密钥` 自动拆分入库；
> - **坚果云 / WebDAV 端到端加密同步**（v1.6.0）：配置窗口新增「坚果云同步」面板，仅上传 AES-256-GCM 密文（`.npsbk`），应用密码与加密口令经 Windows DPAPI 本机保护；支持测试连接、立即上传、拉取智能合并（自动去重并补全缺失的密码/别名/平台）、保存后自动上传、启动时自动拉取；
> - **细节优化**（v1.6.0）：未绑定 2FA 的账号在详情页显示柔和灰字「无 2FA」（不再标红「密钥无效」），并支持鼠标滚轮上下滚动账号列表。

---

## 原项目说明

在 NotchPeninsula 灵动岛上查看与复制 2FA 验证码：盾牌图标 + 账号别名 + 六位码，下缘那条细线是剩余时间，绿 → 琥珀 → 红三档变色。

密钥用 Windows DPAPI 加密后只存本地，**插件不发起任何网络请求**。支持扫码添加、多账号轮播、加密备份与换设备迁移。

| 项 | 值 |
| --- | --- |
| 插件标识 | `com.nps.twofactor` |
| 程序集 | `Nps2FA.dll` |
| 宿主要求 | NotchPeninsula **2.2.3** 及以上 |
| 目标框架 | `net10.0-windows10.0.19041.0` |

## 主要能力

- **岛上常驻**：盾牌图标（有账户绿 / 未配灰）+ 别名 + 6 位验证码，剩余时间以细线显示
- **点一下即复制**：可选「悬浮才显示」与「隐私遮码」，防止旁人看到
- **多账号轮播**：每个账号可单独勾选「上岛」，详情页逐条查看
- **扫码添加**：贴入 `otpauth://` 链接或密钥，窗口内即时算出验证码
- **加密备份 / 迁移**：DPAPI 加密导出，换设备可导入；密钥始终不离开本机

## 安装

1. 从[插件市场](https://nps.georgewu.top/market)搜索「2FA验证器」安装，或下载 `Nps2FA.dll`；
2. 放进 NotchPeninsula 安装目录的 `plugins\` 文件夹；
3. 重启宿主，右键岛上的盾牌图标打开配置窗口。

## 文档

- 配置教程：<https://nps-plugins.yzhdemeng.dpdns.org/guide/twofactor>
- 更新日志：<https://nps-plugins.yzhdemeng.dpdns.org/changelog/twofactor>
- 本仓库内的 [`配置教程.md`](配置教程.md) 为同一份内容的离线版

## 从源码构建

```powershell
dotnet build -c Release --no-dependencies
```

需要 .NET 10 SDK，且先把宿主编译到 `bin\Release`（插件引用宿主的 `NotchPeninsula.dll`）。产物在 `bin\Release\net10.0-windows10.0.19041.0\Nps2FA.dll`。

工程里带一个验证工程（`tests/SelfTest`），断言 csproj 的 `<Version>`、dll 内编入的版本与代码里的兜底常量三者一致。

## 目录

```
src/            插件源码（入口、组件、详情页、TOTP、密钥库、配置窗口）
tests/          自检工程（TOTP 参考向量、二维码、存储、布局）
开发笔记.md     架构说明、密钥库格式与踩坑记录（开发向）
配置教程.md     面向用户的使用说明
```

## 说明

本插件只通过宿主公开的插件契约交互，**不修改宿主任何源码**。宿主为开源项目：[GEORGEWWWU/NotchPeninsula](https://github.com/GEORGEWWWU/NotchPeninsula)。
