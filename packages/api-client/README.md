# API Client

Build, send and save HTTP requests without leaving Semi Coder.

- **Collections** in the side bar: your requests, grouped, each with its method. Click one to open it in a tab.
  **Right-click** a request to open, send, duplicate, move it to another collection or delete it; right-click a
  collection to add a request to it, rename or delete it.
- **A request tab** for each request: method, URL and **Send**, with tabs for **Params** (kept in step with the
  URL), **Headers**, **Body** and **Auth** (Bearer token or Basic).
- **Bodies:** JSON, text, url-encoded form, **form data with file uploads** (each field Text or File; **Add Files…**
  picks them), or **a file as the whole body** (sent with its type, from its extension).
- **The response** below it: status, time and size, the body (JSON indented and highlighted), the headers and the
  cookies it set.
- **Cookies**, like a browser: responses set them, and later requests to the same site send them back. The
  **Cookies** panel lists them by domain; edit a value, remove one, add one or clear them all.
- **Environments**: variables such as `{{baseUrl}}` or `{{token}}`, used in URLs, headers, bodies and auth. Switch
  environments from the side bar to send the same requests to local, staging or production.

Everything is drawn by Semi Coder itself, so it looks and feels like the rest of the editor, and follows your theme.

## Use it

1. Install it from Semi Coder's Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it run: it includes a small
   program that sends your requests.
2. Open the **API Client** tab in the secondary side bar (or run **API Client: Open**). An example collection is
   there to start with.
3. **New Request**, type a URL, press **Send** (or Enter in the URL).

| Command | |
|---|---|
| API Client: Open | Shows the collections |
| API Client: New Request | Adds a request and opens it |

Needs Semi Coder 0.5.0 or later (extension panels).

## Where your requests are saved

In the open folder, in `.api-client/collections.json`: commit it to share your collections with your team. With no
folder open, they're saved in your profile (`~/.coder/api-client/collections.json`). Changes save automatically.

Environment values are saved in the same file, so keep real secrets out of it (use a `{{token}}` you fill in
locally, or an environment that isn't committed).

Cookies are kept apart, in your profile (`~/.coder/api-client/cookies.json`), never in the project: they're often
sign-ins.

## How it works

The program keeps your collections and sends the requests (.NET's HTTP client, redirects followed, compressed
responses decoded, 2-minute timeout). It shows its interface with Semi Coder's panel API (`panel/show`) and reacts to what
you do in it (`panel/event`). Its source is in
[`programs/api-client`](https://github.com/HamzaBaghdadi/coder-extensions/tree/main/programs/api-client).

## License

Apache License 2.0, like this repository.
