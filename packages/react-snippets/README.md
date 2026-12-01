# React Snippets

34 snippets for React components and hooks. Type a prefix, pick it from the suggestion list, then press Tab to move between the placeholders. Component snippets name the component after the
file: in `user-card.tsx`, `rfc` writes `export default function UserCard()`.

They appear in `.tsx` and `.jsx` files, with TypeScript types in `.tsx` files and plain JavaScript in `.jsx` files.

For Next.js and React Native, install **Next.js Snippets** or **React Native Snippets** alongside this one.

| Prefix | Inserts |
|---|---|
| `rfc` | Function component, exported as default, named after the file |
| `rfcp` | Function component with a props type, exported as default |
| `rfce` | Function component with export default at the end of the file |
| `rafce` | Arrow function component with export default at the end of the file |
| `rafc` | Arrow function component with a named export |
| `rmemo` | Component wrapped in memo |
| `rcc` | Class component, exported as default |
| `reb` | Error boundary class component with a fallback |
| `rctx` | A context, its provider component and a hook that reads it |
| `rhook` | A custom hook with state and an effect |
| `us` | `const [state, setState] = useState()` |
| `ue` | useEffect with a dependency list |
| `uec` | useEffect that returns a cleanup function |
| `ule` | useLayoutEffect with a dependency list |
| `um` | `const value = useMemo(() => ..., [])` |
| `ucb` | `const handler = useCallback(() => {}, [])` |
| `ur` | `const ref = useRef()` |
| `uctx` | `const value = useContext(Context)` |
| `ured` | `const [state, dispatch] = useReducer(reducer, initialState)` |
| `uid` | `const id = useId()` |
| `utr` | `const [isPending, startTransition] = useTransition()` |
| `udv` | `const deferred = useDeferredValue(value)` |
| `uas` | `const [state, formAction, isPending] = useActionState(action, initialState)` |
| `uopt` | `const [optimistic, addOptimistic] = useOptimistic(state, update)` |
| `ufs` | `const { pending } = useFormStatus()` (from `react-dom`) |
| `imr` | `import React from "react"` |
| `imrh` | `import { useState } from "react"` |
| `rroot` | Renders `<App />` into the page with createRoot (main.tsx, index.jsx) |
| `rmap` | `{items.map((item) => <li key={item.id}>...</li>)}` |
| `rcond` | `{condition && (...)}` |
| `rtern` | `{condition ? a : b}` |
| `rfrag` | `<>...</>` |
| `rsus` | `<Suspense fallback={...}>` |
| `rlazy` | `const Component = lazy(() => import("./Component"))` |

## License

Written for Semi Coder. Licensed under the Apache License 2.0, like the rest of this repository. React is a
trademark of Meta Platforms, Inc. The logo on the icon is from [Simple Icons](https://simpleicons.org) (CC0). This extension is not made or
endorsed by Meta.
