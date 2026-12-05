# Polhem.JsonRpc

[English](README.md) | **繁體中文**

[![Build CI](https://github.com/polhem-dev/polhem-jsonrpc/actions/workflows/build-ci.yml/badge.svg)](https://github.com/polhem-dev/polhem-jsonrpc/actions/workflows/build-ci.yml)
[![Quality Gate Status](https://sonarcloud.io/api/project_badges/measure?project=polhem-dev_polhem-jsonrpc&metric=alert_status)](https://sonarcloud.io/project/overview?id=polhem-dev_polhem-jsonrpc)
[![Bugs](https://sonarcloud.io/api/project_badges/measure?project=polhem-dev_polhem-jsonrpc&metric=bugs)](https://sonarcloud.io/project/overview?id=polhem-dev_polhem-jsonrpc)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=polhem-dev_polhem-jsonrpc&metric=vulnerabilities)](https://sonarcloud.io/project/overview?id=polhem-dev_polhem-jsonrpc)
[![Code Smells](https://sonarcloud.io/api/project_badges/measure?project=polhem-dev_polhem-jsonrpc&metric=code_smells)](https://sonarcloud.io/project/overview?id=polhem-dev_polhem-jsonrpc)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=polhem-dev_polhem-jsonrpc&metric=coverage)](https://sonarcloud.io/project/overview?id=polhem-dev_polhem-jsonrpc)

以 System.Text.Json 實作的 .NET JSON-RPC 2.0 套件：與傳輸無關的伺服器、ASP.NET Core 端點與用戶端，
拆成多個 NuGet 套件發佈，應用程式只引用需要的部分。

它是依約定運作的 JSON-RPC，不是通用的 JSON-RPC：方法名為 `ProgId.Action`，傳入一個 request 類別、傳出一個 response 類別，
回應前也可以先[串流送出項目](#串流回應)；依這個約定找到方法，不需要註冊。理由與它排除的場景見[設計取向與不適用的場景](#設計取向與不適用的場景)。

每一版的變更見 [CHANGELOG](CHANGELOG.zh-TW.md)。

## 套件

| 套件 | 內容 | 依賴 |
|------|------|------|
| [Polhem.JsonRpc](https://www.nuget.org/packages/Polhem.JsonRpc) | 伺服器與用戶端共用的訊息型別、錯誤碼與傳輸抽象 | 只有 .NET |
| [Polhem.JsonRpc.Server](https://www.nuget.org/packages/Polhem.JsonRpc.Server) | dispatcher：方法解析、參數繫結、filter，以及 in-process 傳輸 | `Polhem.JsonRpc` |
| [Polhem.JsonRpc.AspNetCore](https://www.nuget.org/packages/Polhem.JsonRpc.AspNetCore) | ASP.NET Core 端點（`MapJsonRpc`）與 HTTP 請求處理 | `Polhem.JsonRpc.Server`、ASP.NET Core |
| [Polhem.JsonRpc.Client](https://www.nuget.org/packages/Polhem.JsonRpc.Client) | `JsonRpcConnector`：HTTP 傳輸、batch、notification 與請求攔截器 | `Polhem.JsonRpc` |
| [Polhem.JsonRpc.Payload](https://www.nuget.org/packages/Polhem.JsonRpc.Payload) | 選用：包住 `params` 與 `result` 的 payload 外殼，含 codec、gzip、AES-CBC-HMAC 加密與防重放 frame | `Polhem.JsonRpc` |
| [Polhem.JsonRpc.Payload.Client](https://www.nuget.org/packages/Polhem.JsonRpc.Payload.Client) | 選用：`PayloadConnector`，每次呼叫自動封裝參數、開啟結果 | `Polhem.JsonRpc.Payload`、`Polhem.JsonRpc.Client` |
| [Polhem.JsonRpc.Payload.Server](https://www.nuget.org/packages/Polhem.JsonRpc.Payload.Server) | 選用：開啟外殼並檢查 frame 的伺服器 filter | `Polhem.JsonRpc.Payload`、`Polhem.JsonRpc.Server` |

伺服器端應用程式引用 `Polhem.JsonRpc.AspNetCore`（不是 ASP.NET Core 的 host 則引用 `Polhem.JsonRpc.Server`），
用戶端應用程式只引用 `Polhem.JsonRpc.Client`。要加密 payload 的應用程式，用戶端加上 `Polhem.JsonRpc.Payload.Client`，
伺服器加上 `Polhem.JsonRpc.Payload.Server`。

應用程式的所有 Polhem.JsonRpc 套件請一起升級到同一版。每個套件都接受它所依賴套件的任何更新版本，所以單獨升級一個套件時，
它可能與較舊的套件一起執行：例如 `Polhem.JsonRpc.Server` 1.3.0 搭配 1.3.0 以前的 `Polhem.JsonRpc.Payload.Server`，
加密串流方法的項目會以未加密的形式送出。只升級用戶端或只升級伺服器之前，請先看 [CHANGELOG](CHANGELOG.zh-TW.md)
中標為**破壞性變更**的條目。

這些套件不依賴 [Polhem 框架](https://github.com/polhem-dev/polhem)。Polhem 用它們實作自己的 API，
以 payload 套件處理加密與壓縮，並以自己的 filter 處理授權。

## 快速上手

伺服器（ASP.NET Core）：

```csharp
builder.Services.AddSingleton<IJsonRpcObjectFactory, AppObjectFactory>();
builder.Services.AddJsonRpcServer();
app.MapJsonRpc("/api");

// "Calculator.Add"：ProgId "Calculator" 指定物件，action "Add" 指定方法。
public sealed class AppObjectFactory : IJsonRpcObjectFactory
{
    public object? CreateObject(string progId, JsonRpcRequestContext context) => progId switch
    {
        "Calculator" => new Calculator(),
        _ => null,
    };
}

public sealed class Calculator
{
    // 參數是 AddRequest、回傳是 AddResponse，所以可被呼叫。
    public AddResponse Add(AddRequest request) => new() { Sum = request.A + request.B };
}
```

用戶端：

```csharp
using var http = new HttpClient { BaseAddress = new Uri("http://localhost:5080/api") };
var rpc = new JsonRpcConnector(new HttpTransport(http));
var added = await rpc.InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 });
```

## 方法怎麼被找到

方法名的格式是 `ProgId.Action`，例如 `Calculator.Add`。不需要註冊任何方法，伺服器依下列規則找到它。

| 步驟 | 規則 |
|------|------|
| 名稱 | `ProgId.Action`。ProgId 可用英數字、底線、連字號；action 可用英數字、底線；各最多 64 字。action 比對區分大小寫；ProgId 原樣交給 factory。ProgId `rpc` 由規格保留，一律找不到。 |
| 物件 | 由應用程式的 `IJsonRpcObjectFactory.CreateObject(progId, context)` 建立呼叫要執行的物件，回傳 `null` 代表不認得這個 ProgId。呼叫結束後物件會交給 `ReleaseObjectAsync`。 |
| Action | 該物件上公開、非泛型、恰好一個參數的實例方法；第二個參數是 `IJsonRpcStream<T>` 時可以有兩個參數（[串流回應](#串流回應)）。同名而符合條件的方法有一個以上時視為不明確，當作找不到。 |
| 約定 | 參數型別名為 `{Action}Request`、回傳型別（或 `Task<T>`／`ValueTask<T>` 的結果型別）名為 `{Action}Response` 的方法才能被呼叫：`AddResponse Add(AddRequest request)`。串流方法的項目型別名為 `{Action}Item`。其他公開方法一律當作不存在。要換規則就設定 `JsonRpcServerOptions.MethodPolicy`。 |
| 參數 | `params` 必須是 JSON 物件，反序列化成 request（預設 camelCase 名稱）。沒有 `params` 或為陣列時回 `-32602 Invalid params`。 |
| 結果 | 回傳的 response 物件成為 `result`。 |
| Id | 字串、整數或 `null`，原樣回傳。帶小數或指數的數字（`1.0`、`1e2`），或超出 64 位元整數的數字，會回 `-32600 Invalid Request` 且 id 為 `null`，因為規格不建議使用這些值；請使用整數或字串。 |
| 錯誤 | 名稱、物件或 action 找不到時回 `-32601 Method not found`。丟 `JsonRpcErrorException` 可回傳自訂的錯誤碼與訊息；其他例外一律回 `-32603 Internal error`，不帶出例外訊息。 |

## 串流回應

方法可以在回傳 response 之前先送出項目，例如邊產生邊送出的回答文字。做法是加上第二個參數，也就是串流寫入器，
項目型別依 action 命名：

```csharp
// 「Calculator.Countdown」：傳入 CountdownRequest，送出 CountdownItem 項目，最後回傳 CountdownResponse。
public async Task<CountdownResponse> Countdown(CountdownRequest request, IJsonRpcStream<CountdownItem> stream)
{
    for (var value = request.From; value > 0; value--)
    {
        await stream.WriteAsync(new CountdownItem { Value = value });
    }
    return new CountdownResponse { Count = request.From };
}
```

用戶端每收到一個項目就交給 callback，最後取得結果：

```csharp
var countdown = await rpc.InvokeStreamingAsync<CountdownItem, CountdownResponse>(
    "Calculator.Countdown", new CountdownRequest { From = 3 },
    (item, cancellationToken) =>
    {
        Console.WriteLine(item.Value);
        return ValueTask.CompletedTask;
    });
```

- **線上格式。** 用戶端要求 `text/event-stream`，伺服器以 server-sent events 回應：每個項目一則 `rpc.item`
  notification，`params` 帶請求的 `id` 與項目 `value`，最後是 response。一次呼叫仍是一個 HTTP 請求，沒有 session，
  也不能續傳。格式記在 [ADR-005](maintainers/adr/adr-005-streaming-responses.md)（英文），供其他語言的用戶端實作。
- **誰能呼叫。** 呼叫端不能讀取串流時，串流方法不會執行：這種呼叫，以及放在 batch 裡的同一個呼叫，會回 `-32600`，
  `data.reason` 為 `streaming-required` 或 `streaming-not-allowed-in-batch`。以串流方式呼叫一般方法，會得到零個項目的回應。
  因此把既有方法改成串流方法，會弄壞目前呼叫它的用戶端；請另外新增方法。
- **速度與取消。** `WriteAsync` 等傳輸層收下項目才完成，所以讀取慢的用戶端會讓方法跟著變慢；可以從多個執行緒呼叫。
  用戶端斷線時 `stream.CancellationToken` 會被取消，請把它傳給耗時的工作。
- **用戶端的上限。** `HttpTransport.MaxStreamEventSize`（4 MiB）、`MaxStreamSize`（64 MiB）與 `StreamIdleTimeout`
  （60 秒完全沒有資料）達到時會中止請求。串流的標頭到達後 `HttpClient.Timeout` 就不再作用，要限制整次呼叫請設定
  `JsonRpcClientOptions.Timeout`。
- **經過 proxy。** 伺服器在 `JsonRpcHttpOptions.StreamKeepAliveInterval`（15 秒）沒有寫入時送出一行 SSE 註解，
  讓 proxy 不會因閒置而斷線。proxy 必須不緩衝地轉送串流：回應以 `X-Accel-Buffering: no` 要求 nginx 這麼做，其他 proxy
  需自行設定，端點也不要套用 response 壓縮。
- **同一個程序內。** `InProcessTransport` 也能串流，項目與 response 都相同。

## 設計取向與不適用的場景

固定的形狀（`ProgId.Action` 名稱、傳入一個 request 類別、傳出一個 response 類別）是刻意的：讓 API 可以演進，
而不會弄壞已經部署出去的前端。request 或 response 類別新增成員，不會影響在那之前建置的前端：前端沒送的成員，
在伺服器端繫結為預設值；前端不認得的結果成員則略過。新舊前端繼續呼叫同一個方法，不必維護 `v1`、`v2` 兩套端點。
這在 System.Text.Json 的預設設定下成立；設定 `JsonUnmappedMemberHandling.Disallow` 或
`RespectRequiredConstructorParameters` 就會關掉這個行為。

同一個選擇也排除了「方法名稱和參數由別人訂好」的協定。這些套件不實作 Language Server Protocol、
Model Context Protocol 或以太坊節點的 API，它們使用 `textDocument/didOpen`、`eth_call` 這類名稱與位置參數；
這類需求適合 [StreamJsonRpc](https://github.com/microsoft/vs-streamjsonrpc) 或
[MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)。它們也不提供伺服器反過來呼叫前端的全雙工連線：
一次呼叫就是一個 HTTP 請求與它的回應，回應結束前可以先[串流送出項目](#串流回應)。

## 範例

| 範例 | 示範內容 |
|------|----------|
| [QuickStart.Server](samples/QuickStart.Server/README.zh-TW.md) | 以 ASP.NET Core minimal API 架設伺服器 |
| [QuickStart.Client](samples/QuickStart.Client/README.zh-TW.md) | 從主控台程式發出一般呼叫、處理錯誤、notification、batch 與串流呼叫 |
| [QuickStart.Contracts](samples/QuickStart.Contracts) | 兩端共用的 request 與 response 類別 |
| [PayloadQuickStart.Server](samples/PayloadQuickStart.Server/README.zh-TW.md) | 伺服器端：加密的參數與結果，以及防重放 |
| [PayloadQuickStart.Client](samples/PayloadQuickStart.Client/README.zh-TW.md) | 主控台程式以 `PayloadConnector` 做同一件事，含加密串流與重複的序號被拒絕 |

## 擴充點

**filter** 會包在伺服器端每個呼叫外面執行。丟出 `JsonRpcErrorException` 可以拒絕呼叫；在 `next` 之前可改寫
`context.Request.Params`，之後可改寫 `context.Result`：

```csharp
public sealed class ApiKeyFilter(string expectedKey) : IJsonRpcFilter
{
    public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
    {
        context.Transport.Headers.TryGetValue("X-Api-Key", out var key);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key ?? ""), Encoding.UTF8.GetBytes(expectedKey)))
        {
            throw new JsonRpcErrorException(-32001, "Unauthorized");
        }
        return next(context);
    }
}

builder.Services.AddJsonRpcServer(options => options.Filters.Add(new ApiKeyFilter(apiKey)));
```

串流方法的項目不會經過 `context.Result`。會改寫結果的 filter，也要透過 `context.StreamItemSerializer` 改寫項目，
否則就拒絕串流方法。使用 `UsePayload` 時，請把它排在 payload filter 之後，並包住它找到的函式：排在 payload filter
前面的 filter 若已設定函式，payload filter 會拒絕這次串流呼叫；而取代 payload filter 的函式，會讓加密呼叫的項目以明文送出。
詳見 `IJsonRpcFilter`。

用戶端的 HTTP header 屬於 `HttpClient` 的事，用 `DelegatingHandler` 加上。要在每次呼叫改寫參數與結果，
就在 `JsonRpcClientOptions.Interceptors` 加一個 `IJsonRpcClientInterceptor`。串流呼叫的項目只會交給
`InvokeStreamingAsync` 的 callback，不會經過 interceptor。

```csharp
public sealed class ApiKeyHandler(string key) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Add("X-Api-Key", key);
        return base.SendAsync(request, cancellationToken);
    }
}

using var http = new HttpClient(new ApiKeyHandler(apiKey) { InnerHandler = new HttpClientHandler() }) { BaseAddress = endpoint };
```

## 加密 payload

HTTPS 保護的是連線。若參數與結果還需要端對端保護，或呼叫不得被重放，就加上選用的 payload 套件：伺服器用
`Polhem.JsonRpc.Payload.Server`，用戶端用 `Polhem.JsonRpc.Payload.Client`。它們把 `params` 與 `result` 放進外殼，外殼可以是一般 JSON、
編碼（codec 加 gzip，預設 body 達 256 bytes 才壓縮）或加密（AES-256-CBC 加 HMAC-SHA256），並可加上拒絕重複序號的 frame。

```csharp
// 伺服器：金鑰與防重放規則由應用程式提供。
builder.Services.AddJsonRpcServer(options => options.UsePayload(payloadOptions, new MyPayloadPolicy()));

// 用戶端：呼叫方式與 JsonRpcConnector 相同；每次呼叫自動封裝參數、開啟結果。
var rpc = new PayloadConnector(connector, new PayloadProcessor(payloadOptions), new PayloadConnectorOptions { KeyProvider = () => sessionKey });
var added = await rpc.InvokeAsync<AddResponse>("Calculator.Add", request);
```

兩端使用相同的 `PayloadOptions` 設定；金鑰如何協商由應用程式決定。
串流呼叫用 `PayloadConnector.InvokeStreamingAsync`。每個項目都以請求的格式傳送，加密項目綁定它的請求與它在串流中的位置，
所以項目被丟棄、重複、調換、從別的呼叫移入，或串流被截短，都會無法開啟。同一個請求被執行兩次時，兩次的內容仍可能被拼接，
除非防重放機制拒絕第二次；見 [docs/security.zh-TW.md](docs/security.zh-TW.md)。要自行封裝的用戶端，則在 `JsonRpcConnector` 前後
呼叫 `PayloadProcessor.WrapRequest` 與 `UnwrapResult`。[PayloadQuickStart](samples/PayloadQuickStart.Server/README.zh-TW.md)
範例完整跑過一遍，[ADR-002](maintainers/adr/adr-002-payload-packages.md)（英文）說明格式，其他用戶端可依此實作。

## 一次呼叫的處理流程

一般呼叫從用戶端經過 HTTP 端點與 dispatcher 到方法、再回到用戶端的時序圖（含 payload 外殼），見
[docs/request-flow.zh-TW.md](docs/request-flow.zh-TW.md)；串流呼叫的時序圖見 [docs/streaming.zh-TW.md](docs/streaming.zh-TW.md)。

## 安全性

套件如何防範惡意的呼叫端與網路、哪些事留給應用程式負責，以及已知限制，見
[docs/security.zh-TW.md](docs/security.zh-TW.md)。

## 設計

套件切分與主要設計取捨的理由，記錄在 [ADR-001](maintainers/adr/adr-001-package-split-and-design.md)（英文）；payload 套件的理由在
[ADR-002](maintainers/adr/adr-002-payload-packages.md)（英文）；串流回應的理由在
[ADR-005](maintainers/adr/adr-005-streaming-responses.md)（英文）。

## 參與貢獻

見 [CONTRIBUTING.md](CONTRIBUTING.md)（英文）。

## 授權

[MIT](LICENSE)
