# 串流呼叫的處理流程

[English](streaming.md) | **繁體中文**

一次串流呼叫透過 HTTP 時發生了什麼。串流呼叫是一次一般呼叫，只是它的方法在回應之前先送出項目，所以本文件只說明與
[request-flow.zh-TW.md](request-flow.zh-TW.md) 不同的地方，請先讀那一份。怎麼撰寫與呼叫串流方法見 README 的
[串流回應](../README.zh-TW.md#串流回應)；線上格式與背後的理由見 [ADR-005](../maintainers/adr/adr-005-streaming-responses.md)（英文）。

## 總覽

用戶端要求 `text/event-stream`。伺服器以 server-sent events 回答串流方法：方法每寫出一個項目就送一則 `rpc.item`
notification，最後一個事件是 response。這次呼叫仍然是一個 HTTP 請求，結束後伺服器不保留任何狀態。

```mermaid
sequenceDiagram
    participant App as 呼叫端
    participant Cli as 用戶端<br/>(connector + transport)
    participant H as HTTP 端點
    participant D as Dispatcher
    participant M as 串流方法

    App->>Cli: InvokeStreamingAsync(method, params, onItem)
    Cli->>H: POST，Accept: application/json, text/event-stream
    H->>D: DispatchStreamingAsync(request, sink)
    D->>H: 開始串流（200、text/event-stream）
    D->>M: 以請求與 stream writer 呼叫
    loop 每個項目
        M->>D: stream.WriteAsync(item)
        D->>H: rpc.item notification
        H-->>Cli: data: 事件
        Cli->>App: onItem(item)
    end
    M-->>D: Response
    D-->>H: 最終 response
    H-->>Cli: data: 事件（最後一個）
    Cli-->>App: 具型別的結果
```

## 伺服器

只有在 `Accept` header 明確列出 `text/event-stream`、而且 body 是一個有效請求時，`JsonRpcHttpHandler` 才走串流路徑；batch
一律走一般路徑。它交給 dispatcher 的是一個 event-stream sink，而不是 JSON body。

dispatcher 跟處理一般呼叫一樣解析方法、執行 filter，直到串流方法即將執行前才開始串流。所以被拒絕的呼叫、找不到方法的呼叫，
或方法本身不是串流方法的呼叫，仍然以 JSON 與一般的狀態碼回答。

```mermaid
sequenceDiagram
    participant H as JsonRpcHttpHandler
    participant D as JsonRpcDispatcher
    participant F as Filters
    participant M as 串流方法
    participant S as Event-stream sink

    H->>D: DispatchStreamingAsync(request, sink)
    D->>D: 找方法，確認它可以串流
    D->>F: 執行 filter
    F->>F: PayloadFilter 設定項目序列化方式（選用）
    F->>D: 呼叫方法
    D->>S: StartAsync：200、text/event-stream，送出 header
    S->>S: 開始送 keep-alive 註解
    D->>M: Call(request, stream writer)
    loop 每個項目
        M->>D: WriteAsync(item)
        D->>D: 序列化項目（有 payload filter 時由它封裝）
        D->>S: rpc.item notification
        S->>S: 寫出一個 data: 事件並 flush
    end
    M-->>D: Response
    D-->>H: 最終 response
    H->>S: WriteResponseAsync：停止 keep-alive，寫出最後一個事件
```

- **寫入會排隊。** `WriteAsync` 可以從多個執行緒呼叫；dispatcher 一次只寫一個項目、依單一順序，每次都等事件 flush
  出去才完成。因此讀取慢的用戶端會讓方法跟著變慢。
- **Keep-alive。** 超過 `JsonRpcHttpOptions.StreamKeepAliveInterval` 沒有寫入時，sink 會寫一行 SSE 註解，避免 proxy 因閒置而斷線。
- **串流開始後才發生的錯誤**，會以最終的 `error` response 送進串流，因為 `200` 狀態碼已經送出。
  `JsonRpcHttpOptions.StatusCodeSelector` 不適用。
- **方法返回後才寫入**會擲出 `InvalidOperationException`。

## 用戶端

`JsonRpcConnector.InvokeStreamingAsync` 需要實作 `IJsonRpcStreamingTransport` 的傳輸層，`HttpTransport` 與
`InProcessTransport` 都有實作。`HttpTransport` 會邊收邊讀，不把整個回答先緩衝起來。

```mermaid
sequenceDiagram
    participant App as 呼叫端
    participant Con as JsonRpcConnector
    participant Tr as HttpTransport
    participant Srv as 伺服器

    App->>Con: InvokeStreamingAsync(method, params, onItem)
    Con->>Con: 指定 id、開始計時<br/>Interceptors.OnRequestAsync
    Con->>Tr: SendStreamingAsync(request, onNotification)
    Tr->>Srv: POST，收到 header 就開始讀
    alt 以 text/event-stream 回答
        loop 直到最終 response
            Srv-->>Tr: data: 事件
            Tr->>Tr: 檢查單一事件與整個串流的上限，重設閒置計時
            Tr->>Con: onNotification(rpc.item)
            Con->>App: onItem(item)，完成後才讀下一個事件
        end
        Srv-->>Tr: data: 最終 response
    else 以 JSON 回答
        Srv-->>Tr: application/json（零個項目的呼叫）
    end
    Tr-->>Con: JsonRpcResponse
    Con->>Con: Interceptors.OnResponseAsync，檢查 id
    Con-->>App: 具型別的結果，或把 error 擲為例外
```

- **項目一次一個。** `onItem` 完成後才會讀下一個事件。
- **上限。** `HttpTransport.MaxStreamEventSize`、`MaxStreamSize` 與 `StreamIdleTimeout` 分別限制單一事件、整個串流，
  以及完全沒有資料的時間；串流呼叫收到 JSON 回答時也套用相同的上限。標頭到達後 `HttpClient.Timeout` 就不再作用，
  所以限制整次呼叫的是 `JsonRpcClientOptions.Timeout`。
- **`rpc.item` 以外的 notification** 會被略過。串流中出現伺服器發出的 request 會被拒絕。

## 取消與失敗

沒有第二條通道可以送出取消：關閉 HTTP 請求就是取消，兩個方向都一樣。

| 發生什麼 | 結果 |
|----------|------|
| 呼叫端取消、達到用戶端上限，或 `onItem` 擲出例外 | 用戶端中止 HTTP 請求並擲出例外。伺服器看到請求被中止，取消 `stream.CancellationToken`。 |
| 方法擲出例外 | 已寫出的項目維持已寫出；最終 response 是 `error`。 |
| 伺服器寫給呼叫端時失敗 | 方法被取消，不寫最終 response，因為已經沒有人會讀。 |
| 串流在最終 response 之前就結束 | 用戶端擲出例外。 |

## 加密的串流

使用 `PayloadConnector.InvokeStreamingAsync` 時，每個項目都以請求的格式傳送，並用請求的 codec 與金鑰封裝。
加密的項目沒有自己的 frame，而是綁定它的請求以及它在串流中的位置。

```mermaid
sequenceDiagram
    participant PC as PayloadConnector
    participant PF as PayloadFilter

    PC->>PC: WrapRequest，再以送出的請求摘要<br/>建立 stream opener
    PC->>PF: 加密的請求
    PF->>PF: OpenRequest，再以收到的請求摘要<br/>建立 stream sealer
    loop 項目 n = 0, 1, 2 …
        PF->>PC: 以方向、摘要、n 與 method 封裝的項目
        PC->>PC: OpenItem 只接受 n
    end
    PF->>PC: 以方向、摘要、項目數與 method 封裝的結果
    PC->>PC: OpenResult 檢查項目數
```

- **請求摘要**是加密請求原樣的雜湊值，兩端各自計算，從不出現在線上。它讓一次呼叫的項目無法被搬到另一次呼叫。
- **每個項目的 HMAC 都涵蓋它的序號**，所以項目被丟棄、重複或調換順序都會無法開啟。
- **最終結果綁定項目數**以及專屬的方向，所以被截短的串流，或用一般呼叫的結果來結束的串流，都會無法開啟。
- **結果採用哪種綁定，取決於呼叫怎麼進來。** 經由串流路徑進來的呼叫，即使方法不是串流方法，也以串流結果回答，項目數為 0。
  這就是 `HttpTransport` 在一般呼叫上從不送出 `text/event-stream` 的原因。
- **不涵蓋的部分。** Plain 與 Encoded 的串流沒有 HMAC。`error` response 沒有驗證。同一個加密請求被送到伺服器兩次時，
  會產生兩條可以被拼接的串流，除非防重放機制拒絕第二次。見 [security.zh-TW.md](security.zh-TW.md)。

## 不會以串流處理的情況

| 情況 | 回答 |
|------|------|
| 以串流方式呼叫非串流方法 | 一般的 JSON response；用戶端當成零個項目的呼叫 |
| 不以串流方式呼叫串流方法 | 方法不執行：`-32600`，`data.reason` 為 `streaming-required` |
| batch 中的串流方法 | 該呼叫不執行：`-32600`，`data.reason` 為 `streaming-not-allowed-in-batch`；其他呼叫照常執行 |
| 以 notification 呼叫串流方法 | 方法不執行，也不回答 |
