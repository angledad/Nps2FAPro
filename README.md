# Nps2FA — 双因素验证上岛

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
