# 一次呼叫的處理流程

[English](request-flow.md) | **繁體中文**

一次一般呼叫透過 HTTP，從呼叫端的 `InvokeAsync` 到拿回結果之間發生了什麼。串流呼叫建立在這條路徑之上，見
[streaming.zh-TW.md](streaming.zh-TW.md)。各步驟背後的理由記在各節連結的設計紀錄（英文）；設定值與預設值寫在持有它們的
選項說明裡。

## 總覽

一次呼叫會經過三層：用戶端（`Polhem.JsonRpc.Client`）負責組請求、讀回應；HTTP 端點（`Polhem.JsonRpc.AspNetCore`）
負責收發 HTTP；dispatcher（`Polhem.JsonRpc.Server`）負責找方法、跑 filter、呼叫方法。

payload 套件是選用的，在兩端各掛一個點，把 `params` 與 `result` 包進外殼（envelope）。不用它時，兩端傳的就是一般 JSON。

傳輸層可以替換。`InProcessTransport` 在同一個程序內直接把請求交給 dispatcher，HTTP 端點那一層就不存在，其餘路徑相同。

```mermaid
sequenceDiagram
    participant App as 呼叫端
    participant Cli as 用戶端<br/>(connector + transport)
    participant H as HTTP 端點
    participant D as Dispatcher
    participant Obj as 目標物件

    App->>Cli: InvokeAsync(method, params)
    Cli->>H: HTTP POST（JSON-RPC request）
    H->>D: DispatchMessageAsync
    D->>Obj: 呼叫 ProgId.Action
    Obj-->>D: 回傳值
    D-->>H: JSON-RPC response
    H-->>Cli: HTTP 200 或 204
    Cli-->>App: 結果或例外
```

## 用戶端

`JsonRpcConnector` 負責 JSON-RPC 這一面：指定 `id`、套用逾時、執行 interceptor、確認回應是在回答這個請求，並把 `error`
轉成例外。`HttpTransport` 只負責把位元組送出去、把回答讀回來。

使用 payload 套件時，呼叫端改用 `PayloadConnector`。它包在 `JsonRpcConnector` 外面：呼叫前把參數封進外殼，呼叫後開啟結果。

```mermaid
sequenceDiagram
    participant App as 呼叫端
    participant PC as PayloadConnector<br/>(選用)
    participant Con as JsonRpcConnector
    participant Tr as HttpTransport

    App->>PC: InvokeAsync(method, params, format)
    PC->>PC: WrapRequest 封成外殼
    PC->>Con: InvokeAsync(method, envelope)
    Con->>Con: 指定 id、開始計時<br/>Interceptors.OnRequestAsync
    Con->>Tr: SendAsync(request)
    Tr->>Tr: 序列化後 POST<br/>Accept: application/json
    Tr-->>Con: JsonRpcResponse
    Con->>Con: Interceptors.OnResponseAsync<br/>檢查 id，有 error 就擲出例外
    Con-->>PC: result（JsonElement）
    PC->>PC: UnwrapResult
    PC-->>App: 具型別的結果
```

- 回應必須帶著請求的 `id`，或是 null `id`。伺服器讀不懂的請求會以 null `id` 回答；帶著別的請求 `id` 的回應會被拒絕。
- `error` 會轉成 `JsonRpcClientOptions.ErrorMapper` 傳回的例外，沒有設定時是 `JsonRpcErrorException`。
- `HttpTransport` 在一般呼叫上只指定 `application/json`，不帶 `text/event-stream`。伺服器看到 `text/event-stream`，會把
  呼叫端當成讀取串流的一方（[streaming.zh-TW.md](streaming.zh-TW.md)）。
- batch（`JsonRpcConnector.CreateBatch`）改走 `SendBatchAsync`：一次 POST，回來一個 JSON 陣列。

## 伺服器

`JsonRpcHttpHandler` 只處理 HTTP：檢查 content type 與 body 大小，收集 header 與來源位址交給 dispatcher，並決定狀態碼。
`JsonRpcDispatcher` 依序處理訊息中的每個請求：解析方法並建立物件、執行 filter 管線、釋放物件。任何失敗都只會成為那一筆請求的
error response，不會中斷整個 batch 或 HTTP 請求。

```mermaid
sequenceDiagram
    participant Tr as HttpTransport
    participant H as JsonRpcHttpHandler
    participant D as JsonRpcDispatcher
    participant F as Filters
    participant Obj as 目標物件

    Tr->>H: POST
    H->>H: content type 不對 → 415<br/>body 太大 → 413
    H->>D: DispatchMessageAsync(body, transport info)
    loop 訊息中的每個請求
        D->>Obj: ObjectFactory.CreateObject
        D->>D: 找 action（找不到 → -32601）
        D->>F: 依序執行 filter
        F->>Obj: 綁定參數並呼叫 action
        Obj-->>F: 回傳值
        F-->>D: context.Result
        D->>Obj: ObjectFactory.ReleaseObjectAsync
    end
    D-->>H: 回應（notification 沒有回應）
    H-->>Tr: 200 加 JSON，沒有任何回應時 204
```

- **找方法。** 名稱拆成 `ProgId.Action`。`IJsonRpcObjectFactory` 依 ProgId 建立物件，action 只在
  `IJsonRpcMethodPolicy` 允許的方法中查找；policy 不允許的方法，回應與不存在的方法相同。規則見 README 的
  [方法怎麼被找到](../README.zh-TW.md#方法怎麼被找到)。
- **filter 在找到方法之後才執行**，所以排在 payload filter 前面的 filter（例如存取檢查）會在任何解密之前就做出決定
  （[ADR-001](../maintainers/adr/adr-001-package-split-and-design.md) 決策 2）。
- **不論成功或失敗，物件都會被釋放。** 呼叫成功但釋放失敗時，以釋放的錯誤回應。
- **狀態碼。** 單一請求回 `200`，除非 `JsonRpcHttpOptions.StatusCodeSelector` 另外指定；batch 一律回 `200`。

## payload 外殼

封裝與開啟不碰網路，所以畫成管線。請求與結果走相同的步驟，開啟時反向執行。用戶端封裝請求、開啟結果（`PayloadConnector`）；
伺服器開啟請求、封裝結果（`PayloadFilter`，位於上圖的 filter 管線中）。

```mermaid
flowchart LR
    subgraph 封裝
        A["值"] --> B["codec 序列化"] --> C["gzip"] --> D["frame<br/>版本、時間、序號"] --> E["AES-CBC + HMAC"] --> F["外殼<br/>format、value、type、codec"]
    end
    subgraph 開啟
        G["外殼"] --> H["驗 HMAC、解密"] --> I["拆 frame<br/>檢查時間與序號"] --> J["gunzip<br/>受額度限制"] --> K["解碼成預期的型別"]
    end
```

- **`format` 決定走到哪一步。** Plain（`0`）以一般 JSON 傳值。Encoded（`1`）做序列化與壓縮，要求 frame 時再加上 frame。
  Encrypted（`2`）每一步都做。
- **小的 body 不壓縮。** `GzipPayloadCompressor` 不壓縮低於門檻的 body；讀取端只解壓以 gzip 標頭開頭的 body。
- **HMAC 綁定這次呼叫。** 它涵蓋方向（參數或結果）與 JSON-RPC 的 `method`，所以加密的 payload 不能被搬到別的方法、
  也不能反方向送回（[ADR-003](../maintainers/adr/adr-003-bind-method-into-payload-hmac.md)）。
- **結果以請求的格式回答**，所以送出加密呼叫的用戶端不接受較低的格式。
- **伺服器端由應用程式決定。** `IPayloadServerPolicy` 提供金鑰、方法接受的最低格式、方法是否拒絕重複序號，以及參數要解碼成的型別。
  金鑰從哪裡來不在這些套件的範圍內。

位元組的排列方式（給其他語言的用戶端）見 [ADR-002](../maintainers/adr/adr-002-payload-packages.md)；套件防範哪些攻擊見
[security.zh-TW.md](security.zh-TW.md)。
