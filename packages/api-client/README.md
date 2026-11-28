# API Client

Build, send and save HTTP requests without leaving Coder.

- **Collections** in the side bar: your requests, grouped, each with its method. Click one to open it in a tab.
- **A request tab** for each request: method, URL and **Send**, with tabs for **Params** (kept in step with the
  URL), **Headers**, **Body** (JSON, text or form) and **Auth** (Bearer token or Basic).
- **The response** below it: status, time and size, the body (JSON indented and highlighted) and the headers.
- **Environments**: variables such as `{{baseUrl}}` or `{{token}}`, used in URLs, headers, bodies and auth. Switch
  environments from the side bar to send the same requests to local, staging or production.

Everything is drawn by Coder itself, so it looks and feels like the rest of the editor, and follows your theme.

## Use it

1. Install it from Coder's Extensions view (`Ctrl+Shift+X`). Coder asks whether to let it run: it includes a small
   program that sends your requests.
2. Open the **API Client** tab in the secondary side bar (or run **API Client: Open**). An example collection is
   there to start with.
3. **New Request**, type a URL, press **Send** (or Enter in the URL).

| Command | |
|---|---|
| API Client: Open | Shows the collections |
| API Client: New Request | Adds a request and opens it |

Needs Coder 0.5.0 or later (extension panels).

## Where your requests are saved

In the open folder, in `.api-client/collections.json`: commit it to share your collections with your team. With no
folder open, they're saved in your profile (`~/.coder/api-client/collections.json`). Changes save automatically.

Environment values are saved in the same file, so keep real secrets out of it (use a `{{token}}` you fill in
locally, or an environment that isn't committed).

## How it works

The program keeps your collections and sends the requests (.NET's HTTP client, redirects followed, compressed
responses decoded, 2-minute timeout). It shows its interface with Coder's panel API (`panel/show`) and reacts to what
you do in it (`panel/event`). Its source is in
[`programs/api-client`](https://github.com/HamzaBaghdadi/coder-extensions/tree/main/programs/api-client).

## License

Apache License 2.0, like this repository.
