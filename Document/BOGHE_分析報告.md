# Boghe → ImsApp (.NET 8 + Prism) 移植分析報告

分析日期：2026-08-07
來源：`boghe/`（DoubangoTelecom/boghe，最後更新 2016-02）
目標：`ImsApp/`（.NET 8 WPF + Prism 9.0.537 + Unity）

---

## 1. Boghe 專案結構

`boghe-win32.sln` 共 5 個 C# 專案，全部是 **.NET Framework 3.5 / x86**：

| 專案 | 命名空間 | 型別 | 程式碼量 | 職責 |
|---|---|---|---|---|
| `doubango` | `org.doubango.tinyWRAP` | Library | （外部連結） | SWIG 產生的 C# binding，P/Invoke 到原生 `tinyWRAP.dll` |
| `boghe-core` | `BogheCore` | Library | 114 檔 / 21,280 行<br>(其中 Generated 10 檔 / 6,323 行) | IMS 引擎邏輯：SIP session 封裝、Service 層、Model、XCAP client |
| `boghe-xdm` | `BogheXdm` | Library | 20 檔 / 3,221 行<br>(其中 Generated 16 檔 / 2,921 行) | XDM/XCAP 的 XSD 產生類別（resource-lists、rls-services、common-policy、pres-rules…） |
| `boghe-controls` | `BogheControls` | Library | 14 檔 / 934 行 | 自訂 WPF 控制項（`VideoDisplay` HwndHost、CloseableTabItem、NumericTextBox…） |
| `boghe-app` | `BogheApp` | WinExe | 74 檔 / 13,349 行 + 28 XAML | WPF UI 全部（Window / Screen / Item） |

另有 `boghe-wp8`、`winrt/`（WinRT BackEnd C++ 元件與 proxy stub）→ **本次移植無關，可忽略**。

### boghe-core 內部分層

```
boghe-core/
├─ Sip/            ← doubango session 的 C# 包裝（最核心）
│   MySipStack, MySipSession, MyRegistrationSession, MyAVSession,
│   MyMessagingSession, MyMsrpSession, MyPublicationSession,
│   MySubscriptionSession, MyInviteSession, MyInfoSession
│   Events/  ← 把 doubango callback 轉成 .NET EventArgs
├─ Services/       ← 介面 + Impl
│   ISipService / IConfigurationService / IContactService /
│   IHistoryService / IXcapService / ISoundService /
│   IScreenService / IStateMonitorService / IStorageService / INetworkService
│   Impl/ SipService(.Callback/.Presence/.Preferences)、XcapService(9 個 partial)、
│         ContactService、HistoryService、XmlConfigurationService、
│         IsfConfigurationService、RegConfigurationService、ServiceManager
├─ Model/          ← Contact, Group, Configuration, HistoryEvent…（POCO）
├─ Xcap/           ← MyXcapStack、Callback、MyXcapMessage
├─ Generated/      ← XSD → C# (pidf, rpid, reginfo, data-model, im-iscomposing…)
└─ Utils/          ← StringUtils, UriUtils, Rfc3339DateTime, MySoundPlayer, MyXmlSerializer
```

**重點檔案（依複雜度）：**

- `SipService.Callback.cs` — 1,093 行，doubango 所有 SIP 事件的 dispatcher
- `SipService.cs` — 630 行，stack 生命週期、註冊、Session 管理
- `MyAVSession.cs` — 508 行，語音/視訊通話（VoLTE 主體）
- `MyMsrpSession.cs` + `.Callback.cs` — 876 行，聊天／檔案傳輸
- `MyPublicationSession.cs` — 315 行，Presence PUBLISH

### boghe-app UI 結構（全部 code-behind，無 MVVM）

```
MainWindow (+.Menu/.SipEvents/.Status partial)   ← 主視窗 + Screen 容器
SessionWindow (5 個 partial, 1,710 行)           ← 通話視窗
MessagingWindow (5 個 partial)                   ← 聊天視窗
CallTransferWindow / QoSWindow / RunningAppsWindow
Screens/  ScreenContacts, ScreenHistory, ScreenOptions(11 partial),
          ScreenRegistrations, ScreenWatchers, ScreenAuthentication,
          ScreenContactEdit, ScreenGroupEdit, ScreenAbout
Items/    ItemContact, ItemHistory*, ItemShortMessage, ItemWatcher… (DataTemplate)
Services/Impl/  Win32ServiceManager, SoundService, ScreenService, LogService
```

Screen 切換用自製 `IScreenService` + `BaseScreen`（等同 Prism 的 Region 概念）。

---

## 2. 關鍵阻塞點（必須先解決）

### 🔴 2.1 doubango binding 不在 repo 裡

`doubango/doubango.csproj` 的 100+ 個 `<Compile>` 全部指向：

```
..\..\doubango\bindings\csharp\*.cs
```

也就是 repo **外層**的 `doubango` 目錄。目前 `boghe/` 底下沒有這些檔案 → **現在連編譯都不可能**。

必須依 `Building_Boghe_v2.md` 的做法：

```
myboghe/
├─ doubango/   ← git clone https://github.com/DoubangoTelecom/doubango.git
└─ boghe/      ← 目前這個資料夾
```

而且 `bindings/csharp/*.cs` 是 **SWIG 產生的**，要先建置 doubango 原生專案（`tinyWRAP`）才會有。

### 🔴 2.2 原生 `tinyWRAP.dll` 是 x86 C++ 專案

- 用 VS2008 / Windows SDK 7 / DirectX SDK 建置，現代 VS 2022 需要 retarget，且相依 ffmpeg、libsrtp、opus、speex、openssl 等舊版第三方
- 建置後仍是 **原生 DLL**，.NET 8 一樣能 P/Invoke，但 **process 位元數必須一致**
  - 走 x86 → `ImsApp.csproj` 要加 `<PlatformTarget>x86</PlatformTarget>`
  - 想走 x64 → doubango 全套要重編 x64（工作量大）
- 現成 x64 binary 幾乎找不到，建議先鎖 **x86**

> **這是整個專案最大的風險**。建議第一步就先做 PoC：能不能在現在的機器上建出可用的 `tinyWRAP.dll` + `bindings/csharp`。若做不出來，整個「改現成」的路線要重新評估（替代方案見 §6）。

### 🟡 2.3 授權

Boghe 是 **GPLv3**，doubango 是 GPLv3（商用需另購授權）。若 ImsApp 要閉源或商用發佈，需先釐清授權策略。

---

## 3. .NET 3.5 → .NET 8 相容性掃描

實際掃描結果（`grep` 全 repo）：

| API / 相依 | 現況 | .NET 8 對策 | 風險 |
|---|---|---|---|
| WPF | 大量使用 | .NET 8 原生支援 `UseWPF` | 🟢 低 |
| `HwndHost`（VideoDisplay） | `boghe-controls` | .NET 8 WPF 支援，`user32` P/Invoke 照舊 | 🟢 低 |
| `System.Windows.Forms` | `Win32ServiceManager`、`SessionWindow.SipEvent` | 加 `<UseWindowsForms>true</UseWindowsForms>`，或改用 WPF 對應物（NotifyIcon 建議換 `H.NotifyIcon.Wpf`） | 🟡 中 |
| `System.Drawing` | 8 個檔案（圖片轉換、avatar） | `System.Drawing.Common` 6+ 起僅支援 Windows（本專案 OK），或改用 `WriteableBitmap`/`ImageSharp` | 🟡 中 |
| `IsolatedStorage` | ContactService.Local、HistoryService、IsfConfigurationService、XmlConfigurationService | .NET 8 有 `System.IO.IsolatedStorage`，但**路徑與舊資料不相容**。建議直接改成 `%LocalAppData%\ImsApp\` 明確路徑 | 🟡 中 |
| `Microsoft.Win32` Registry | RegConfigurationService、ScreenOptions.Security | `Microsoft.Win32.Registry` NuGet | 🟢 低 |
| `log4net` v1.2.10（本機 DLL） | 全專案 | 換 `Microsoft.Extensions.Logging` + Serilog（Prism 生態較搭） | 🟡 中（改動點多但機械化） |
| `System.Media.SoundPlayer` + `winmm.dll` PlaySound | SoundService、MySoundPlayer | `System.Windows.Extensions` 套件；或改 NAudio | 🟢 低 |
| `XmlSerializer` | XcapService、ContactService、Generated | .NET 8 支援。注意 trimming/AOT 需關閉或加 `XmlSerializers` | 🟢 低 |
| `Properties/Settings.Designer.cs` + app.config | boghe-app、boghe-controls | 改 `appsettings.json` + `IOptions<>` | 🟡 中 |
| `.resx` / `Resources.Designer.cs` | boghe-app | .NET 8 支援，需重新產生 designer | 🟢 低 |
| SWIG 產生的 binding | doubango 專案 | 通常可直接編（純 P/Invoke + IntPtr），偶有 `[Serializable]`、`HandleRef` 小修 | 🟡 中 |
| `BinaryFormatter` / Remoting / `Thread.Abort` | **未使用** ✅ | — | 🟢 無 |

**結論：純語言/框架層面的移植障礙不大，真正的門檻在 §2 的原生層。**

---

## 4. 架構落差：Boghe 舊架構 vs Prism

| Boghe 做法 | 問題 | Prism 對應 |
|---|---|---|
| `ServiceManager` 抽象類（Service Locator） | 全域單例、難測試 | `IContainerRegistry.RegisterSingleton<ISipService, SipService>()`，建構式注入 |
| `ServiceManager.Dispatcher` 暴露在 Core 層 | Core 依賴 WPF | 注入 `IDispatcherService` 抽象；Core 改成純 .NET |
| `IScreenService` + `BaseScreen` 手刻切換 | 自製導覽 | `IRegionManager` + `RegionNavigation` + `INavigationAware` |
| `SessionWindow` / `MessagingWindow` 直接 `new` + `Show()` | 視窗生命週期散落 | `IDialogService` / `IDialogAware`（或多視窗用 `IWindowManager` 自訂） |
| 事件全走 `event EventHandler<XxxEventArgs>`，UI 直接訂閱 Service | 耦合、易漏 unsubscribe | `IEventAggregator` + `PubSubEvent<T>`，或保留事件但在 ViewModel 層轉接 |
| 全部 code-behind（13k 行） | 無法測試、無法重用 | View（XAML）+ ViewModel（`BindableBase` + `DelegateCommand`）+ `ViewModelLocator` |
| `MyObservableCollection` 自製 | .NET 3.5 缺 API | `ObservableCollection<T>` / `ReadOnlyObservableCollection<T>` |
| partial class 分檔（`.SipEvent.cs` 等） | 其實是不錯的組織方式 | 可沿用到 ViewModel |

### 目前 ImsApp 現況

```
ImsApp/  (net8.0-windows, Prism.Unity 9.0.537)
├─ App.xaml(.cs)          ← PrismApplication，只註冊 MainViewModel
├─ MainWindow.xaml(.cs)
├─ VeiwModel/MainViewModel.cs   ← 空殼（註：資料夾拼字 VeiwModel → ViewModel）
├─ View/  (空)
└─ Model/ (空)
```

**待修正的小問題：**
- `VeiwModel` 拼字錯誤，建議趁早改為 `ViewModel`
- `ImsApp.csproj` 內殘留舊路徑 `C:\...\QATeamProject\ImsApp\.editorconfig` 的絕對路徑 → 應改相對路徑
- `App.xaml.cs` 用手動 `view.DataContext = vm`，建議改 `ViewModelLocationProvider` 自動綁定
- 已引用 `System.IO.Ports`（IMS 用不到，除非要控 modem／AT command）— 確認是否需要

---

## 5. 建議移植路線（分階段）

### Phase 0 — 可行性驗證（最優先，1～2 週）
1. clone doubango 到 `boghe` 同層，嘗試用 VS2022 建 `tinyWRAP`（x86 Release）
2. 產出 `bindings/csharp/*.cs`
3. 建一個 net8.0 Console 專案，`PlatformTarget=x86`，把 binding 加進去，跑最小情境：
   `new SipStack(...)` → `start()` → REGISTER 到測試 IMS core
4. **這步過了才繼續。沒過就走 §6 替代方案。**

### Phase 1 — 底層類別庫移植（無 UI）
建立三個 net8.0 class library：
- `ImsApp.Doubango`（binding，`net8.0-windows`, x86）
- `ImsApp.Xdm`（= boghe-xdm，幾乎全是 Generated XSD，改動極小）
- `ImsApp.Core`（= boghe-core，但**移除 WPF 相依**）
  - `ServiceManager` → DI 註冊
  - `Dispatcher` → `IDispatcherService` 介面
  - log4net → `ILogger<T>`
  - IsolatedStorage → `IStorageService` 實作打到明確路徑
  - 加單元測試（至少 `UriUtils`、`StringUtils`、`Rfc3339DateTime`、XCAP serializer）

> 這階段是「複製 + 改」，約 15k 行手寫程式，但多數只需改 using 與 API 名稱。

### Phase 2 — VoLTE 主流程 MVP（UI 重寫）
只做最小可用：**設定帳號 → 註冊 → 撥打／接聽語音通話**

- `View/ShellView` + `RegionManager`
- `ScreenAuthentication` → `AccountViewModel`
- `ScreenOptions`（先只做 Identity / Network / Security / Codecs 四頁）
- `ScreenRegistrations` → `RegistrationViewModel`
- `SessionWindow` → `CallDialogView` + `CallViewModel`
- `boghe-controls/VideoDisplay` 原樣搬過來（HwndHost 仍可用）

### Phase 3 — 擴充功能（按需求排）
Presence / XCAP 通訊錄 / MSRP 聊天 / 檔案傳輸 / 視訊 / QoS 視窗

---

## 6. 若 doubango 建不起來的替代方案

| 方案 | 說明 | 評估 |
|---|---|---|
| **SIPSorcery** (.NET, MIT) | 純 C# SIP + RTP + WebRTC 堆疊，現役維護中 | 🟢 現代化最佳解，但**沒有 IMS 專屬功能**（IMS-AKA、XCAP、MSRP、P-headers 需自行補），VoLTE 註冊要自己實作 AKAv1-MD5 |
| **PJSIP / pjsua2** + C# wrapper | 成熟 SIP 堆疊，有 IMS 支援 | 🟡 同樣要處理原生 build，但 CMake 現代化程度遠優於 doubango |
| **linphone-sdk** (liblinphone) | 有官方 C# wrapper + NuGet、持續維護（5.5 / 2026） | 🟡 維護性遠優於 doubango，但**缺 IMS-AKA / IPSec / MSRP / XCAP**。詳見 `linphone-sdk_評估報告.md` |
| 續用 doubango | 保留 boghe 全部邏輯 | 🟡 邏輯 100% 可重用，但原生層 2016 年後未更新 |

> ## ✅ 已定案：續用 doubango → 見 [`選型決策與移植計畫.md`](./選型決策與移植計畫.md)
>
> 需求為 **AKAv1-MD5（不可改）+ 語音通話 + SMS over VoLTE**，linphone-sdk 兩項都不支援。
> 好消息是範圍縮小後，**本報告 §7 的工作量估計大幅下修**：boghe-core 實際只需移植約 4,350 行
>（XCAP / MSRP / Presence / boghe-xdm 共約 14,500 行可直接丟棄）。

---

## 7. 工作量粗估

| 項目 | 可重用比例 | 估計 |
|---|---|---|
| doubango 原生建置 | — | **未知（最大變數）**，1～4 週 |
| boghe-xdm → ImsApp.Xdm | 95% | 2～3 天 |
| boghe-core → ImsApp.Core | 80% | 3～4 週 |
| boghe-controls | 90% | 2～3 天 |
| boghe-app UI → Prism MVVM | **20%**（僅 XAML 版面與流程參考） | 6～10 週（全功能）／2～3 週（Phase 2 MVP） |

---

## 8. 下一步建議

1. 確認 **VoLTE 的最小需求範圍**（只要語音通話？還是連 RCS 聊天／Presence 都要？）
2. 確認 **授權策略**（GPLv3 是否可接受）
3. 執行 Phase 0 PoC：doubango 建置 + linphone-sdk 評估
4. 修正現有 `ImsApp` 骨架的小問題（`VeiwModel` 拼字、csproj 絕對路徑）

---

*本報告僅為靜態程式碼分析，未實際編譯 boghe 或 doubango。*
