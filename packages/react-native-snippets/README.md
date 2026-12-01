# React Native Snippets

29 snippets for React Native and Expo Router: components with `StyleSheet` styles, the core components
(`View`, `Text`, `Pressable`, `FlatList`, `TextInput`, `Modal`...), `Platform`, `Alert`, and Expo Router
layouts and screens. Type a prefix, pick it from the suggestion list, then press Tab to move between the placeholders. `rnc` names the component after the file.

They appear in `.tsx` and `.jsx` files, with TypeScript types in `.tsx` files and plain JavaScript in `.jsx` files.

Install **React Snippets** too for hooks and other React code (`us`, `ue`, `rctx`...).

| Prefix | Inserts |
|---|---|
| `rnc` | Component with a View, a Text and StyleSheet styles |
| `rncp` | Component with a props type and StyleSheet styles |
| `rnss` | `const styles = StyleSheet.create({...})` |
| `rnimp` | `import { View, Text } from "react-native"` |
| `rnv` | `<View style={...}>` |
| `rnt` | `<Text style={...}>` |
| `rnp` | `<Pressable onPress={...}>` |
| `rnto` | `<TouchableOpacity onPress={...}>` |
| `rnfl` | `<FlatList data keyExtractor renderItem />` |
| `rnsl` | `<SectionList sections renderItem renderSectionHeader />` |
| `rnsv` | `<ScrollView>` |
| `rnti` | A controlled `<TextInput />` |
| `rnimg` | `<Image source={require("./image.png")} />` |
| `rnimgu` | `<Image source={{ uri }} />` |
| `rnsav` | `<SafeAreaView>` (from `react-native-safe-area-context`) |
| `rnkav` | `<KeyboardAvoidingView> with the right behavior per platform` |
| `rnmodal` | `<Modal visible onRequestClose>` |
| `rnai` | `<ActivityIndicator />` |
| `rnplat` | `Platform.select({ ios, android, default })` |
| `rnos` | Platform.OS === "ios" |
| `rndim` | `const { width, height } = useWindowDimensions()` |
| `rnalert` | `Alert.alert with Cancel and OK buttons` |
| `rnlinking` | `Linking.openURL(url)` |
| `exstack` | _layout.tsx with a Stack |
| `extabs` | _layout.tsx with Tabs |
| `exscreen` | A screen that sets its own header title |
| `exlink` | `<Link href="/">` (from `expo-router`) |
| `exrouter` | `const router = useRouter()` (from `expo-router`) |
| `exparams` | `const { id } = useLocalSearchParams()` |

## License

Written for Semi Coder. Licensed under the Apache License 2.0, like the rest of this repository. React is a
trademark of Meta Platforms, Inc. The icon combines the React logo from [Simple Icons](https://simpleicons.org) (CC0) with a phone
outline. This extension is not made or endorsed by Meta or Expo.
