# Angular for Semi Coder

Angular support for Semi Coder, with the Angular Language Service:

- **Templates understand your components.** In `.html` templates and inline `template:` strings: completions
  for component members, inputs, outputs, pipes and directives; errors as you type (unknown properties,
  wrong types, missing imports); hover with types; go to definition; find references; rename.
- **Control flow and bindings.** `@if`, `@for`, `@switch`, `@defer`, `[property]`, `(event)` and `{{ }}`.
- **73 snippets.** Type `a-` to see them: `a-component`, `a-component-standalone`, `a-service`,
  `a-pipe`, `a-directive`, `a-guard-can-activate`, `a-http-interceptor`, `a-routes`, `a-route-path-lazy`,
  NgRx (`a-ngrx-create-action`, `a-ngrx-create-effect`…), and in templates `a-if`, `a-for`, `a-ngFor`,
  `a-ngModel`, `a-routerLink`, `a-formGroup`…

It works in Angular projects: an `angular.json` in the project, or `@angular/core` in its `package.json`.
TypeScript itself keeps coming from Semi Coder's TypeScript support; this adds what only Angular knows.

## Use it

1. Install it from the Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it run: the Angular
   Language Service is a program (it runs with Node.js).
2. Open an Angular project. The first time, Semi Coder installs the language service with npm (about 50 MB, into
   Semi Coder's extensions folder, not your project); it then starts within seconds when you open a template.

Needs Node.js 20.19+ or 22.12+ (with npm) on your PATH. Your project's own TypeScript is used when it is
installed (`npm install`); the language service's own copy is used otherwise.

## Credits and licenses

- The Angular Language Service (`@angular/language-server`, `@angular/language-service`) is © Google LLC, MIT
  License; npm installs it from the npm registry.
- The snippets in [`snippets/`](snippets) are John Papa's
  [vscode-angular-snippets](https://github.com/johnpapa/vscode-angular-snippets/tree/6a438919d30cd8507b7096afc52ec65e16c3e7a7)
  (commit `6a43891`), MIT License, in [`LICENSE-snippets.txt`](LICENSE-snippets.txt), copied unchanged.
- This package is Apache License 2.0, like this repository. Angular is a trademark of Google LLC; this
  extension is not made or endorsed by Google.
