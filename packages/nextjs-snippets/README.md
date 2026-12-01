# Next.js Snippets

37 snippets for the Next.js App Router: pages, layouts, loading and error files, route handlers,
server actions, metadata, `proxy.ts` and the `next/navigation` hooks. Type a prefix, pick it from the suggestion list, then press Tab to move between the placeholders. `npage` and
`npagep` name the component after the file, so `page.tsx` gets `Page`.

The snippets follow Next.js 15 and 16: `params` and `searchParams` are awaited. They appear in `.tsx` and `.jsx` files, with TypeScript types in `.tsx` files and plain JavaScript in `.jsx` files.
Snippets for files without JSX (route handlers, server actions, `proxy.ts`, `next.config`, metadata) also
appear in `.ts` and `.js` files.

Install **React Snippets** too for components and hooks (`rfc`, `us`, `ue`...).

| Prefix | Inserts |
|---|---|
| `npage` | page.tsx: a page component |
| `npagep` | page.tsx for a dynamic route: awaits params and searchParams |
| `nlayout` | layout.tsx: a nested layout around its children |
| `nrootlayout` | app/layout.tsx: `<html>` and `<body>`, with metadata |
| `nloading` | loading.tsx: shown while the segment loads |
| `nerror` | error.tsx: a client component that catches the segment's errors |
| `nglobalerror` | app/global-error.tsx: replaces the root layout when it fails |
| `nnotfound` | not-found.tsx: shown for notFound() and unknown routes |
| `nroute` | route.ts: a GET, POST, PUT, PATCH or DELETE handler *(also in .ts/.js)* |
| `nroutep` | route.ts for a dynamic route: awaits params *(also in .ts/.js)* |
| `nsa` | A `"use server"` file with an action that takes form data *(also in .ts/.js)* |
| `nuc` | `"use client"` directive *(also in .ts/.js)* |
| `nus` | `"use server"` directive *(also in .ts/.js)* |
| `nucache` | `"use cache"` directive (Cache Components) *(also in .ts/.js)* |
| `nmeta` | `export const metadata` *(also in .ts/.js)* |
| `ngmeta` | Metadata that depends on the route params *(also in .ts/.js)* |
| `ngsp` | The params to prerender a dynamic route with *(also in .ts/.js)* |
| `nviewport` | `export const viewport` *(also in .ts/.js)* |
| `nproxy` | proxy.ts (Next.js 16, formerly middleware.ts) *(also in .ts/.js)* |
| `nmiddleware` | middleware.ts (Next.js 15 and earlier) *(also in .ts/.js)* |
| `nconfig` | next.config.ts / next.config.mjs *(also in .ts/.js)* |
| `ndynamic` | `export const dynamic = "force-dynamic"` *(also in .ts/.js)* |
| `nrevalidateall` | `export const revalidate = 60` *(also in .ts/.js)* |
| `nrevalidate` | `revalidatePath("/")` (from `next/cache`) *(also in .ts/.js)* |
| `nrevalidatetag` | `revalidateTag("tag", "max")` (from `next/cache`) *(also in .ts/.js)* |
| `nredirect` | `redirect("/")` (from `next/navigation`) *(also in .ts/.js)* |
| `nnf` | `notFound()` (from `next/navigation`) *(also in .ts/.js)* |
| `ncookies` | `const cookieStore = await cookies()` (from `next/headers`) *(also in .ts/.js)* |
| `nheaders` | `const headersList = await headers()` (from `next/headers`) *(also in .ts/.js)* |
| `nrouter` | `const router = useRouter()` (from `next/navigation`) |
| `npathname` | `const pathname = usePathname()` (from `next/navigation`) |
| `nsearchparams` | `const searchParams = useSearchParams()` (from `next/navigation`) |
| `nparams` | `const { slug } = useParams()` (from `next/navigation`) |
| `nimg` | `<Image />` (`import Image from "next/image"`) |
| `nlink` | `<Link href="/">` (`import Link from "next/link"`) |
| `nfont` | A Google font from next/font *(also in .ts/.js)* |
| `nform` | `<form action={action}>` |

## License

Written for Semi Coder. Licensed under the Apache License 2.0, like the rest of this repository. The logo on the icon
is from [Simple Icons](https://simpleicons.org) (CC0). Next.js is a trademark of Vercel, Inc.; this extension
is not made or endorsed by Vercel.
