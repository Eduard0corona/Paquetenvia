import { readdirSync, readFileSync, statSync } from "node:fs";
import { posix } from "node:path";
import ts from "typescript";
import { describe, expect, it } from "vitest";

/**
 * Owner decision of 2026-12-29 ("Agregar la prueba", X40): the app never makes an in-app soft navigation to a public
 * tracking page. It stays a design rule after owner decision X41 ("Corregirlo").
 *
 * Before X41, usePublicTracking served one tracking link per mount and PublicTrackingShell read the token from the
 * address once, so an App Router soft navigation from /track/A to /track/B kept showing A and never requested B. Since
 * X41 the shell follows the address (usePathname) and the hook gives each token and API base its own cycle, so that
 * navigation shows and requests B (the JSDoc of usePublicTracking; the hook's unit tests and the public-tracking
 * browser test prove it). The rule stays because tracking links reach the recipient from outside the app (WhatsApp, a
 * copied link), so the page is entered with a full page load, and an in-app path to it would be a new flow that needs
 * its own browser test. This guard parses every app source under src with the TypeScript parser and fails on any of
 * these soft navigations whose target is a /track path, wherever it starts: a link between two tracking pages, or one
 * in a shared component, such as the not-found page that a malformed /track/a/b reaches.
 *
 * - next/link: href and as of <Link> (a string, a template literal or a UrlObject's pathname), and createElement(Link);
 * - next/form: action of <Form>, which navigates on the client when the form is sent;
 * - useRouter() of next/navigation or next/router, and the next/router singleton: push, replace and prefetch;
 * - redirect and permanentRedirect of next/navigation, in any file. Only a redirect while the server renders the first
 *   document of a page load is an HTTP 307 or 308. In a Server Action, in a Server Component rendered for a client
 *   navigation and in a Client Component the router follows it on the client, without a page load, and the same code
 *   serves both cases;
 * - NextResponse.redirect of next/server (src/proxy.ts): the router follows a redirected request of a client
 *   navigation in place;
 * - history.pushState and history.replaceState: Next.js keeps its router in step with them (operations-dashboard-shell
 *   relies on it), so the address changes and nothing remounts.
 *
 * A target points to a tracking page when a value it can take starts with /track, possibly after an origin or an
 * unknown prefix such as `${origin}`, or is a relative track/... path. The guard follows string and template literals,
 * `+`, `?:`, `||`, `??`, `&&`, new URL(...), and identifiers and function calls declared in the same file or imported
 * from another file of src (their return values). Anything else counts as unknown, never as /track.
 *
 * It is a syntactic guard. It does not see a URL computed at run time (the server-built link in a state object),
 * methods of objects, or wrapper components that pass one of their own props to <Link> (Feedback's stepUpHref). The one
 * place that holds a run-time tracking URL, the Operations panel, is pinned below.
 *
 * Allowed, because they make no soft navigation: a plain <a href> and window.location (full page loads), and building
 * the absolute URL to show, copy or share it.
 */
const softNavigationExplanation =
  "Soft navigation to a public tracking page (/track/...). Tracking links reach the recipient from outside the app, " +
  "so the app enters a tracking page only with a full page load: a design rule (X40), kept after X41. " +
  "usePublicTracking follows a change of link (see the JSDoc of usePublicTracking in " +
  "src/tracking/state/use-public-tracking.ts), but an in-app path to /track is a new flow: make it a full page load " +
  "(a plain <a href> or window.location) covered by a browser test, or build the absolute URL only to show, copy or " +
  "share it";

/** Sources by path, relative to apps/web with forward slashes. */
type Sources = ReadonlyMap<string, string>;

interface SoftNavigation {
  readonly path: string;
  readonly line: number;
  readonly column: number;
  readonly form: string;
  /** The target expression as written, on one line. */
  readonly target: string;
  /** One of the values the target can take is a /track path. */
  readonly tracking: boolean;
}

type ImportedName = { readonly module: string; readonly name: string };
type ExportedName =
  | { readonly kind: "local"; readonly name: string }
  | { readonly kind: "module"; readonly module: string; readonly name: string }
  | { readonly kind: "expression"; readonly expression: ts.Expression };

interface ModuleIndex {
  readonly path: string;
  readonly file: ts.SourceFile;
  /** Local name → module and imported name ("default", "*" for a namespace, or the export's name). */
  readonly imports: ReadonlyMap<string, ImportedName>;
  /** Variables and functions declared in the file, at any depth, by name. */
  readonly declarations: ReadonlyMap<string, readonly ts.Node[]>;
  readonly exports: ReadonlyMap<string, ExportedName>;
  readonly starExports: readonly string[];
}

interface Binding {
  readonly index: ModuleIndex;
  readonly node: ts.Node;
}

const unknownValue = "\uE000";
const maximumValues = 256;
const navigationModules = ["next/navigation", "next/router"];
const routerMethods = new Set(["push", "replace", "prefetch"]);
const trackingTarget =
  /^(?:\uE000*(?:[A-Za-z][A-Za-z\d+.-]*:)?\/\/[^/?#\uE000]*)?\uE000*\/track(?=$|[/?#\uE000])|^(?:\.\.?\/)*track(?=$|[/?#\uE000])/;

function unwrap(node: ts.Node): ts.Node {
  let current = node;
  while (
    ts.isParenthesizedExpression(current) ||
    ts.isAsExpression(current) ||
    ts.isSatisfiesExpression(current) ||
    ts.isNonNullExpression(current) ||
    ts.isTypeAssertionExpression(current)
  ) {
    current = current.expression;
  }
  return current;
}

function union(...lists: readonly (readonly string[])[]): string[] {
  return [...new Set(lists.flat())].slice(0, maximumValues);
}

function concat(left: readonly string[], right: readonly string[]): string[] {
  return union(left.flatMap((start) => right.map((end) => start + end)));
}

function hasModifier(node: ts.Node, kind: ts.SyntaxKind): boolean {
  return ts.canHaveModifiers(node) && (ts.getModifiers(node) ?? []).some((modifier) => modifier.kind === kind);
}

function indexModule(path: string, text: string): ModuleIndex {
  const file = ts.createSourceFile(
    path,
    text,
    ts.ScriptTarget.Latest,
    true,
    path.endsWith(".tsx") ? ts.ScriptKind.TSX : ts.ScriptKind.TS,
  );
  const imports = new Map<string, ImportedName>();
  const declarations = new Map<string, ts.Node[]>();
  const exports = new Map<string, ExportedName>();
  const starExports: string[] = [];
  for (const statement of file.statements) {
    if (ts.isImportDeclaration(statement) && ts.isStringLiteral(statement.moduleSpecifier)) {
      const specifier = statement.moduleSpecifier.text;
      const clause = statement.importClause;
      if (clause === undefined || clause.isTypeOnly) continue;
      if (clause.name !== undefined) imports.set(clause.name.text, { module: specifier, name: "default" });
      const bindings = clause.namedBindings;
      if (bindings !== undefined && ts.isNamespaceImport(bindings)) {
        imports.set(bindings.name.text, { module: specifier, name: "*" });
      } else if (bindings !== undefined) {
        for (const element of bindings.elements) {
          imports.set(element.name.text, { module: specifier, name: (element.propertyName ?? element.name).text });
        }
      }
    } else if (ts.isExportDeclaration(statement) && !statement.isTypeOnly) {
      const specifier =
        statement.moduleSpecifier !== undefined && ts.isStringLiteral(statement.moduleSpecifier)
          ? statement.moduleSpecifier.text
          : undefined;
      if (statement.exportClause === undefined) {
        if (specifier !== undefined) starExports.push(specifier);
      } else if (ts.isNamedExports(statement.exportClause)) {
        for (const element of statement.exportClause.elements) {
          const name = (element.propertyName ?? element.name).text;
          exports.set(
            element.name.text,
            specifier === undefined ? { kind: "local", name } : { kind: "module", module: specifier, name },
          );
        }
      }
    } else if (ts.isExportAssignment(statement) && !statement.isExportEquals) {
      exports.set("default", { kind: "expression", expression: statement.expression });
    } else if (ts.isFunctionDeclaration(statement) && statement.name !== undefined) {
      if (hasModifier(statement, ts.SyntaxKind.ExportKeyword)) {
        const exported = hasModifier(statement, ts.SyntaxKind.DefaultKeyword) ? "default" : statement.name.text;
        exports.set(exported, { kind: "local", name: statement.name.text });
      }
    } else if (ts.isVariableStatement(statement) && hasModifier(statement, ts.SyntaxKind.ExportKeyword)) {
      for (const declaration of statement.declarationList.declarations) {
        if (ts.isIdentifier(declaration.name)) {
          exports.set(declaration.name.text, { kind: "local", name: declaration.name.text });
        }
      }
    }
  }
  const visit = (node: ts.Node): void => {
    if (
      (ts.isVariableDeclaration(node) || ts.isFunctionDeclaration(node)) &&
      node.name !== undefined &&
      ts.isIdentifier(node.name)
    ) {
      declarations.set(node.name.text, [...(declarations.get(node.name.text) ?? []), node]);
    }
    ts.forEachChild(node, visit);
  };
  visit(file);
  return { path, file, imports, declarations, exports, starExports };
}

/** Finds every soft navigation of the app's sources and works out whether its target is a /track path. */
function createSoftNavigationScanner(sources: Sources) {
  const modules = new Map<string, ModuleIndex>();

  const moduleAt = (path: string): ModuleIndex => {
    let index = modules.get(path);
    if (index === undefined) {
      const text = sources.get(path);
      if (text === undefined) throw new Error(`${path} is not an app source`);
      index = indexModule(path, text);
      modules.set(path, index);
    }
    return index;
  };

  const resolveModule = (from: string, specifier: string): string | undefined => {
    const base = specifier.startsWith("@/")
      ? posix.join("src", specifier.slice(2))
      : specifier.startsWith(".")
        ? posix.join(posix.dirname(from), specifier)
        : undefined;
    if (base === undefined) return undefined;
    return [base, `${base}.ts`, `${base}.tsx`, `${base}/index.ts`, `${base}/index.tsx`].find((candidate) =>
      sources.has(candidate),
    );
  };

  const exported = (path: string, name: string, depth: number): Binding[] => {
    if (depth > 16) return [];
    const index = moduleAt(path);
    const entry = index.exports.get(name);
    if (entry?.kind === "expression") return [{ index, node: entry.expression }];
    if (entry?.kind === "local") return bindings(index, entry.name, depth + 1);
    if (entry?.kind === "module") {
      const target = resolveModule(path, entry.module);
      return target === undefined ? [] : exported(target, entry.name, depth + 1);
    }
    for (const star of index.starExports) {
      const target = resolveModule(path, star);
      const found = target === undefined ? [] : exported(target, name, depth + 1);
      if (found.length > 0) return found;
    }
    return [];
  };

  /** What a name stands for in a module: its own declarations, or what it imports from another app source. */
  const bindings = (index: ModuleIndex, name: string, depth = 0): Binding[] => {
    const local = index.declarations.get(name);
    if (local !== undefined) return local.map((node) => ({ index, node }));
    const imported = index.imports.get(name);
    if (imported === undefined || imported.name === "*") return [];
    const target = resolveModule(index.path, imported.module);
    return target === undefined ? [] : exported(target, imported.name, depth + 1);
  };

  const refersTo = (index: ModuleIndex, node: ts.Node, from: readonly string[], name: string): boolean => {
    const current = unwrap(node);
    if (ts.isIdentifier(current)) {
      const imported = index.imports.get(current.text);
      return imported !== undefined && from.includes(imported.module) && imported.name === name;
    }
    if (ts.isPropertyAccessExpression(current) && ts.isIdentifier(current.expression)) {
      const imported = index.imports.get(current.expression.text);
      return imported !== undefined && from.includes(imported.module) && imported.name === "*" && current.name.text === name;
    }
    return false;
  };

  const resolved = (
    index: ModuleIndex,
    name: string,
    stack: Set<string>,
    pick: (binding: Binding, stack: Set<string>) => string[],
  ): string[] => {
    const key = `${index.path}#${name}`;
    if (stack.has(key) || stack.size > 16) return [unknownValue];
    stack.add(key);
    try {
      const found = bindings(index, name);
      return found.length === 0 ? [unknownValue] : union(...found.map((binding) => pick(binding, stack)));
    } finally {
      stack.delete(key);
    }
  };

  const returnValues = (body: ts.Node, index: ModuleIndex, stack: Set<string>): string[] => {
    const returned: ts.Expression[] = [];
    const visit = (node: ts.Node): void => {
      if (ts.isReturnStatement(node)) {
        if (node.expression !== undefined) returned.push(node.expression);
      } else if (!ts.isFunctionLike(node) && !ts.isClassLike(node)) {
        ts.forEachChild(node, visit);
      }
    };
    ts.forEachChild(body, visit);
    return returned.length === 0 ? [unknownValue] : union(...returned.map((value) => values(value, index, stack)));
  };

  const functionValues = (node: ts.Node, index: ModuleIndex, stack: Set<string>): string[] => {
    const current = unwrap(node);
    if (ts.isFunctionDeclaration(current) || ts.isFunctionExpression(current) || ts.isArrowFunction(current)) {
      if (current.body === undefined) return [unknownValue];
      return ts.isBlock(current.body) ? returnValues(current.body, index, stack) : values(current.body, index, stack);
    }
    if (ts.isVariableDeclaration(current) && current.initializer !== undefined) {
      return functionValues(current.initializer, index, stack);
    }
    return [unknownValue];
  };

  const valueOf = ({ index, node }: Binding, stack: Set<string>): string[] => {
    if (ts.isVariableDeclaration(node)) {
      return node.initializer === undefined ? [unknownValue] : values(node.initializer, index, stack);
    }
    return ts.isFunctionDeclaration(node) ? [unknownValue] : values(node as ts.Expression, index, stack);
  };

  const returnsOf = ({ index, node }: Binding, stack: Set<string>): string[] => functionValues(node, index, stack);

  /** The values an expression can take; `unknownValue` stands for any part that cannot be read from the source. */
  function values(expression: ts.Expression, index: ModuleIndex, stack: Set<string>): string[] {
    const node = unwrap(expression);
    if (ts.isStringLiteralLike(node)) return [node.text];
    if (ts.isTemplateExpression(node)) {
      let result = [node.head.text];
      for (const span of node.templateSpans) {
        result = concat(concat(result, values(span.expression, index, stack)), [span.literal.text]);
      }
      return result;
    }
    if (ts.isBinaryExpression(node)) {
      switch (node.operatorToken.kind) {
        case ts.SyntaxKind.PlusToken:
          return concat(values(node.left, index, stack), values(node.right, index, stack));
        case ts.SyntaxKind.BarBarToken:
        case ts.SyntaxKind.QuestionQuestionToken:
        case ts.SyntaxKind.AmpersandAmpersandToken:
          return union(values(node.left, index, stack), values(node.right, index, stack));
        default:
          return [unknownValue];
      }
    }
    if (ts.isConditionalExpression(node)) {
      return union(values(node.whenTrue, index, stack), values(node.whenFalse, index, stack));
    }
    if (ts.isObjectLiteralExpression(node)) {
      // A UrlObject: next/link and the router build the address from its pathname.
      for (const property of node.properties) {
        if (property.name === undefined || property.name.getText(index.file).replace(/["']/g, "") !== "pathname") continue;
        if (ts.isPropertyAssignment(property)) return values(property.initializer, index, stack);
        if (ts.isShorthandPropertyAssignment(property)) return values(property.name, index, stack);
      }
      return [unknownValue];
    }
    if (ts.isIdentifier(node)) return resolved(index, node.text, stack, valueOf);
    if (ts.isNewExpression(node) && ts.isIdentifier(node.expression) && node.expression.text === "URL") {
      const path = node.arguments?.[0];
      return path === undefined ? [unknownValue] : values(path, index, stack);
    }
    if (ts.isPropertyAccessExpression(node) && (node.name.text === "href" || node.name.text === "pathname")) {
      return values(node.expression, index, stack);
    }
    if (ts.isCallExpression(node)) {
      const callee = unwrap(node.expression);
      const first = node.arguments[0];
      if (ts.isIdentifier(callee) && (callee.text === "String" || callee.text === "encodeURI") && first !== undefined) {
        return values(first, index, stack);
      }
      if (ts.isPropertyAccessExpression(callee) && callee.name.text === "toString") {
        return values(callee.expression, index, stack);
      }
      if (ts.isIdentifier(callee)) return resolved(index, callee.text, stack, returnsOf);
    }
    return [unknownValue];
  }

  const softNavigations = (path: string): SoftNavigation[] => {
    const index = moduleAt(path);
    const routers = new Set<string>();
    const routerMethodNames = new Map<string, string>();
    const found: SoftNavigation[] = [];

    const isUseRouterCall = (node: ts.Node): boolean => {
      const current = unwrap(node);
      return ts.isCallExpression(current) && refersTo(index, current.expression, navigationModules, "useRouter");
    };
    const isRouter = (node: ts.Node): boolean => {
      const current = unwrap(node);
      return (
        (ts.isIdentifier(current) && routers.has(current.text)) ||
        refersTo(index, current, ["next/router"], "default") ||
        isUseRouterCall(current)
      );
    };
    const isHistory = (node: ts.Node): boolean => {
      const current = unwrap(node);
      return (
        (ts.isIdentifier(current) && current.text === "history") ||
        (ts.isPropertyAccessExpression(current) && current.name.text === "history")
      );
    };
    const navigationComponent = (tag: ts.Node): "link" | "form" | undefined => {
      if (refersTo(index, tag, ["next/link"], "default")) return "link";
      if (refersTo(index, tag, ["next/form"], "default")) return "form";
      return undefined;
    };
    const targetProps = { link: ["href", "as"], form: ["action"] } as const;
    const record = (form: string, at: ts.Node, target: ts.Expression | undefined): void => {
      if (target === undefined) return;
      const start = index.file.getLineAndCharacterOfPosition(at.getStart(index.file));
      found.push({
        path,
        line: start.line + 1,
        column: start.character + 1,
        form,
        target: target.getText(index.file).replace(/\s+/g, " "),
        tracking: values(target, index, new Set()).some((value) => trackingTarget.test(value)),
      });
    };

    const collectRouters = (node: ts.Node): void => {
      if (ts.isVariableDeclaration(node) && node.initializer !== undefined && isUseRouterCall(node.initializer)) {
        if (ts.isIdentifier(node.name)) routers.add(node.name.text);
        if (ts.isObjectBindingPattern(node.name)) {
          for (const element of node.name.elements) {
            const method = (element.propertyName ?? element.name).getText(index.file);
            if (routerMethods.has(method) && ts.isIdentifier(element.name)) {
              routerMethodNames.set(element.name.text, method);
            }
          }
        }
      }
      ts.forEachChild(node, collectRouters);
    };
    collectRouters(index.file);

    const visit = (node: ts.Node): void => {
      if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
        const component = navigationComponent(node.tagName);
        if (component !== undefined) {
          for (const attribute of node.attributes.properties) {
            if (!ts.isJsxAttribute(attribute) || !ts.isIdentifier(attribute.name)) continue;
            const name = attribute.name.text;
            if (!(targetProps[component] as readonly string[]).includes(name)) continue;
            const initializer = attribute.initializer;
            const target =
              initializer === undefined
                ? undefined
                : ts.isJsxExpression(initializer)
                  ? initializer.expression
                  : ts.isStringLiteral(initializer)
                    ? initializer
                    : undefined;
            record(`next/${component} ${name}`, attribute, target);
          }
        }
      } else if (ts.isCallExpression(node)) {
        const callee = unwrap(node.expression);
        const [first, second, third] = node.arguments;
        if (ts.isPropertyAccessExpression(callee) && routerMethods.has(callee.name.text) && isRouter(callee.expression)) {
          record(`router.${callee.name.text}`, node, first);
        } else if (ts.isIdentifier(callee) && routerMethodNames.has(callee.text)) {
          record(`router.${routerMethodNames.get(callee.text)}`, node, first);
        } else if (refersTo(index, callee, ["next/navigation"], "redirect")) {
          record("redirect", node, first);
        } else if (refersTo(index, callee, ["next/navigation"], "permanentRedirect")) {
          record("permanentRedirect", node, first);
        } else if (
          ts.isPropertyAccessExpression(callee) &&
          callee.name.text === "redirect" &&
          refersTo(index, callee.expression, ["next/server"], "NextResponse")
        ) {
          record("NextResponse.redirect", node, first);
        } else if (
          ts.isPropertyAccessExpression(callee) &&
          (callee.name.text === "pushState" || callee.name.text === "replaceState") &&
          isHistory(callee.expression)
        ) {
          record(`history.${callee.name.text}`, node, third);
        } else if (
          ((ts.isIdentifier(callee) && callee.text === "createElement") ||
            (ts.isPropertyAccessExpression(callee) && callee.name.text === "createElement")) &&
          first !== undefined &&
          second !== undefined &&
          ts.isObjectLiteralExpression(unwrap(second))
        ) {
          const component = navigationComponent(first);
          if (component !== undefined) {
            for (const property of (unwrap(second) as ts.ObjectLiteralExpression).properties) {
              const name = property.name?.getText(index.file).replace(/["']/g, "");
              if (name === undefined || !(targetProps[component] as readonly string[]).includes(name)) continue;
              if (ts.isPropertyAssignment(property)) record(`next/${component} ${name}`, property, property.initializer);
              if (ts.isShorthandPropertyAssignment(property)) record(`next/${component} ${name}`, property, property.name);
            }
          }
        }
      }
      ts.forEachChild(node, visit);
    };
    visit(index.file);
    return found;
  };

  return { softNavigations };
}

const fixturePath = "src/fixture.tsx";

const describeSoftNavigation = (site: SoftNavigation): string =>
  `${site.path}:${site.line}:${site.column} ${site.form} → ${site.target}`;

/** The soft navigations of `src/fixture.tsx` among synthetic sources. */
function scan(files: Readonly<Record<string, string>>): SoftNavigation[] {
  return createSoftNavigationScanner(new Map(Object.entries(files))).softNavigations(fixturePath);
}

function appSourcePaths(directory = "src"): string[] {
  return readdirSync(directory).flatMap((name) => {
    const path = posix.join(directory, name);
    if (statSync(path).isDirectory()) return appSourcePaths(path);
    return /\.tsx?$/.test(name) && !name.includes(".test.") ? [path] : [];
  });
}

let appScan: { readonly paths: readonly string[]; readonly sites: readonly SoftNavigation[] } | undefined;

/** Every soft navigation in the app's sources (tests are not app code), parsed once for the whole file. */
function scanApp(): { readonly paths: readonly string[]; readonly sites: readonly SoftNavigation[] } {
  if (appScan === undefined) {
    const paths = appSourcePaths();
    const scanner = createSoftNavigationScanner(new Map(paths.map((path) => [path, readFileSync(path, "utf8")])));
    appScan = { paths, sites: paths.flatMap((path) => scanner.softNavigations(path)) };
  }
  return appScan;
}

/** Source lines of a synthetic file. */
const code = (...lines: string[]): string => lines.join("\n");

/** One synthetic violation per covered form; the guard must report exactly one soft navigation to /track. */
const coveredForms: ReadonlyArray<{
  readonly label: string;
  readonly form: string;
  readonly line: number;
  readonly source: string;
  readonly others?: Readonly<Record<string, string>>;
}> = [
  {
    label: "<Link href> with a string",
    form: "next/link href",
    line: 2,
    source: code('import Link from "next/link";', 'export const A = () => <Link href="/track/abc">Ver</Link>;'),
  },
  {
    label: "<Link href> with a template literal",
    form: "next/link href",
    line: 3,
    source: code(
      'import Link from "next/link";',
      "export const A = ({ token }: { token: string }) => (",
      "  <Link href={`/track/${token}`}>Ver</Link>",
      ");",
    ),
  },
  {
    label: "<Link href> with a UrlObject pathname",
    form: "next/link href",
    line: 2,
    source: code(
      'import Link from "next/link";',
      'export const A = () => <Link href={{ pathname: "/track/abc", query: { a: "1" } }} />;',
    ),
  },
  {
    label: "a renamed Link with an absolute URL on the same origin",
    form: "next/link href",
    line: 3,
    source: code(
      'import NextLink from "next/link";',
      "export const A = ({ origin, token }: { origin: string; token: string }) =>",
      "  <NextLink href={`${origin}/track/${token}`} />;",
    ),
  },
  {
    label: "<Link as>",
    form: "next/link as",
    line: 3,
    source: code(
      'import Link from "next/link";',
      "export const A = ({ t }: { t: string }) =>",
      '  <Link href={{ pathname: "/ops" }} as={"/track/" + t} />;',
    ),
  },
  {
    label: "<Link href> through a constant of the same file",
    form: "next/link href",
    line: 4,
    source: code(
      'import Link from "next/link";',
      "export function A({ token }: { token: string }) {",
      '  const trackingHref = "/track/" + token;',
      "  return <Link href={trackingHref}>Ver</Link>;",
      "}",
    ),
  },
  {
    label: "<Link href> through a helper imported from another file",
    form: "next/link href",
    line: 3,
    source: code(
      'import Link from "next/link";',
      'import { trackingPath } from "@/tracking/paths";',
      "export const A = ({ t }: { t: string }) => <Link href={trackingPath(t)} />;",
    ),
    others: {
      "src/tracking/paths.ts": code(
        "export function trackingPath(token: string): string {",
        "  return `/track/${token}`;",
        "}",
      ),
    },
  },
  {
    label: "createElement(Link, { href })",
    form: "next/link href",
    line: 3,
    source: code(
      'import Link from "next/link";',
      'import { createElement } from "react";',
      'export const a = createElement(Link, { href: "/track/abc" });',
    ),
  },
  {
    label: "<Form action>",
    form: "next/form action",
    line: 2,
    source: code('import Form from "next/form";', 'export const A = () => <Form action="/track"><input name="t" /></Form>;'),
  },
  {
    label: "router.push of next/navigation",
    form: "router.push",
    line: 4,
    source: code(
      'import { useRouter } from "next/navigation";',
      "export function useOpen() {",
      "  const router = useRouter();",
      "  return (token: string) => router.push(`/track/${token}`);",
      "}",
    ),
  },
  {
    label: "router.replace of a renamed useRouter",
    form: "router.replace",
    line: 4,
    source: code(
      'import { useRouter as useAppRouter } from "next/navigation";',
      "export function useOpen() {",
      "  const appRouter = useAppRouter();",
      '  return () => appRouter.replace("/track/abc", { scroll: false });',
      "}",
    ),
  },
  {
    label: "useRouter().prefetch",
    form: "router.prefetch",
    line: 3,
    source: code(
      'import { useRouter } from "next/navigation";',
      "export function usePrefetch() {",
      '  useRouter().prefetch("/track/abc");',
      "}",
    ),
  },
  {
    label: "a push taken from useRouter()",
    form: "router.push",
    line: 4,
    source: code(
      'import { useRouter } from "next/navigation";',
      "export function useOpen() {",
      "  const { push } = useRouter();",
      '  return () => push("/track/abc");',
      "}",
    ),
  },
  {
    label: "router.push of next/router with a UrlObject",
    form: "router.push",
    line: 4,
    source: code(
      'import { useRouter } from "next/router";',
      "export function useOpen() {",
      "  const router = useRouter();",
      '  return () => router.push({ pathname: "/track/abc" });',
      "}",
    ),
  },
  {
    label: "the next/router singleton",
    form: "router.replace",
    line: 2,
    source: code('import Router from "next/router";', 'export const open = () => Router.replace("/track/abc");'),
  },
  {
    label: "redirect of next/navigation",
    form: "redirect",
    line: 3,
    source: code(
      'import { redirect } from "next/navigation";',
      "export default function Page() {",
      '  redirect("/track/abc");',
      "}",
    ),
  },
  {
    label: "permanentRedirect of next/navigation",
    form: "permanentRedirect",
    line: 3,
    source: code(
      'import { permanentRedirect } from "next/navigation";',
      "export async function move(token: string) {",
      "  permanentRedirect(`/track/${token}`);",
      "}",
    ),
  },
  {
    label: "redirect through a namespace import",
    form: "redirect",
    line: 2,
    source: code(
      'import * as navigation from "next/navigation";',
      'export const go = () => navigation.redirect("/track/abc");',
    ),
  },
  {
    label: "NextResponse.redirect of next/server",
    form: "NextResponse.redirect",
    line: 3,
    source: code(
      'import { NextResponse, type NextRequest } from "next/server";',
      "export function proxy(request: NextRequest) {",
      '  return NextResponse.redirect(new URL("/track/abc", request.url));',
      "}",
    ),
  },
  {
    label: "window.history.pushState",
    form: "history.pushState",
    line: 1,
    source: code('export const go = () => window.history.pushState(null, "", "/track/abc");'),
  },
  {
    label: "history.replaceState through a constant",
    form: "history.replaceState",
    line: 3,
    source: code(
      "export function go(token: string) {",
      "  const trackingUrl = `/track/${token}`;",
      '  history.replaceState(null, "", trackingUrl);',
      "}",
    ),
  },
];

/** Code that must stay allowed: no soft navigation, or a soft navigation to another page. */
const allowedCode: ReadonlyArray<{
  readonly label: string;
  readonly source: string;
  /** The soft navigations the guard reads in it, none of them to /track. */
  readonly sites?: readonly string[];
}> = [
  {
    label: "a plain <a href> (a full page load)",
    source: code("export const A = ({ token }: { token: string }) => <a href={`/track/${token}`}>Ver</a>;"),
  },
  {
    label: "window.location (a full page load)",
    source: code(
      "export function open(token: string) {",
      "  window.location.assign(`/track/${token}`);",
      '  window.location.href = "/track/abc";',
      "}",
    ),
  },
  {
    label: "the absolute URL shown, copied and shared through wa.me",
    source: code(
      "const share = (url: string) => `https://wa.me/?text=${encodeURIComponent(url)}`;",
      "export const A = ({ url }: { url: string }) => (",
      "  <>",
      "    <input readOnly value={url} />",
      '    <a href={share(url)} target="_blank" rel="noopener noreferrer">WhatsApp</a>',
      "    <button onClick={() => void navigator.clipboard.writeText(url)}>Copiar</button>",
      "  </>",
      ");",
    ),
  },
  {
    label: "soft navigations to other pages, the tracking API and hub",
    source: code(
      'import Link from "next/link";',
      'import { useRouter } from "next/navigation";',
      "export function A({ id }: { id: string }) {",
      "  const router = useRouter();",
      "  void fetch(`/api/v1/tracking/${id}`);",
      '  void fetch("/hubs/tracking");',
      "  router.push(`/ops/orders/${id}`);",
      '  return <Link href={id === "" ? "/ops/inbox" : `/ops/orders/${id}/tracking`}>x</Link>;',
      "}",
    ),
    sites: ["router.push", "next/link href"],
  },
  {
    label: "string and array methods named like router methods",
    source: code(
      "export function f(pathname: string, paths: string[]) {",
      '  paths.push("/track/abc");',
      '  return pathname.replace("/track/", "");',
      "}",
    ),
  },
  {
    label: "a condition that tests a tracking path but navigates elsewhere",
    source: code(
      'import Link from "next/link";',
      "export const A = ({ path }: { path: string }) =>",
      '  <Link href={path.startsWith("/track/") ? "/login" : "/ops"}>x</Link>;',
    ),
    sites: ["next/link href"],
  },
  {
    label: "a redirect that is not the Next.js one",
    source: code("function redirect(to: string) {", "  return to;", "}", 'export const f = () => redirect("/track/abc");'),
  },
  {
    label: "history.pushState to the driver stops",
    source: code('export const go = (host: Window) => host.history.pushState(null, "", "/driver/stops");'),
    sites: ["history.pushState"],
  },
];

describe("the soft-navigation guard itself", () => {
  it.each(coveredForms)("catches $label", ({ form, line, source, others }) => {
    const found = scan({ [fixturePath]: source, ...others }).filter((site) => site.tracking);
    expect(found.map(({ form: foundForm, line: foundLine }) => ({ form: foundForm, line: foundLine }))).toEqual([
      { form, line },
    ]);
    expect(describeSoftNavigation(found[0] as SoftNavigation)).toMatch(new RegExp(`^src/fixture\\.tsx:${line}:\\d+ `));
  });

  it.each(allowedCode)("allows $label", ({ source, sites = [] }) => {
    const found = scan({ [fixturePath]: source });
    expect(found.filter((site) => site.tracking).map(describeSoftNavigation)).toEqual([]);
    expect(found.map((site) => site.form)).toEqual(sites);
  });

  it("explains the design rule and points to the hook's JSDoc", () => {
    expect(softNavigationExplanation).toContain("only with a full page load: a design rule (X40), kept after X41");
    expect(softNavigationExplanation).toContain("covered by a browser test");
    expect(softNavigationExplanation).toContain(
      "the JSDoc of usePublicTracking in src/tracking/state/use-public-tracking.ts",
    );
    const hook = readFileSync("src/tracking/state/use-public-tracking.ts", "utf8");
    expect(hook).toContain("Identity contract (X41): each `token` + `apiBaseUrl` pair is its own link");
    expect(hook).toContain("tracking-soft-navigation-policy.test.ts");
  });
});

describe("no soft navigation to a tracking page in the app", () => {
  it("reads the app's own soft navigations", () => {
    const { paths, sites } = scanApp();
    expect(paths.length).toBeGreaterThan(100);
    expect(sites.filter((site) => site.form === "next/link href").length).toBeGreaterThan(10);
    expect(sites.some((site) => site.form === "router.push")).toBe(true);
  });

  it("finds none whose target is a /track path", () => {
    const { sites } = scanApp();
    expect(sites.filter((site) => site.tracking).map(describeSoftNavigation), softNavigationExplanation).toEqual([]);
  });
});

/**
 * Every place of the web app that builds, checks or holds a /track URL today, and why it passes. The tracking URL is
 * built by the API ({PublicTracking:PublicBaseUrl}/track/{token}); the web app never builds one from a token. Outside
 * src, next.config.ts rewrites /track/:token to the /track shell on the server (no navigation) and public/sw.js keeps
 * /track network-only.
 */
const currentTrackingUrlUses: ReadonlyArray<{ readonly path: string; readonly marker: string; readonly why: string }> = [
  {
    path: "src/operations/api/tracking-link-api.ts",
    marker: "value === `${url.origin}/track/${token}`",
    why: "checks that the server-built URL is exactly https://{host}/track/{token}: a comparison, no navigation",
  },
  {
    path: "src/operations/state/tracking-link-controller.ts",
    marker: "await clipboard.writeText(state.url);",
    why: "keeps the URL in memory while it is shown and copies it («Copiar enlace»)",
  },
  {
    path: "src/operations/components/operations-tracking-link.tsx",
    marker: "value={state.url}",
    why: "shows the URL in a read-only field and hands it to the WhatsApp share; its only <Link> is the MFA step-up",
  },
  {
    path: "src/operations/contracts/tracking-link-share.ts",
    marker: "return `https://wa.me/?text=${encodeURIComponent(trackingLinkShareText(publicId, url))}`;",
    why: "«Enviar por WhatsApp»: a wa.me address whose text carries the URL percent-encoded, opened by a plain <a>",
  },
  {
    path: "src/tracking/routing/public-tracking-route.ts",
    marker: "const TRACKING_PATH = /^\\/track\\/",
    why: "parses the address the tracking page was loaded with",
  },
  {
    path: "src/security/security-headers.ts",
    marker: 'pathname.startsWith("/track/")',
    why: "picks the tracking headers for a request path",
  },
  {
    path: "src/auth/components/bff-session-bootstrap.tsx",
    marker: 'path.startsWith("/track/")',
    why: "skips the session bootstrap on the public pages",
  },
];

describe("allowed: building the tracking URL to show, copy or share it", () => {
  it.each(currentTrackingUrlUses)("$path $why", ({ path, marker }) => {
    expect(readFileSync(path, "utf8")).toContain(marker);
    const sites = scanApp().sites.filter((site) => site.path === path);
    expect(sites.filter((site) => site.tracking).map(describeSoftNavigation), softNavigationExplanation).toEqual([]);
  });

  it("hands the run-time URL of the Operations panel only to the read-only field and the WhatsApp share", () => {
    const path = "src/operations/components/operations-tracking-link.tsx";
    expect(scanApp().sites.filter((site) => site.path === path).map((site) => `${site.form} → ${site.target}`)).toEqual([
      "next/link href → state.stepUpHref",
    ]);
    const file = ts.createSourceFile(path, readFileSync(path, "utf8"), ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
    const readers: string[] = [];
    const visit = (node: ts.Node): void => {
      if (ts.isJsxAttribute(node) && node.initializer !== undefined && /\bstate\.url\b/.test(node.initializer.getText(file))) {
        const element = node.parent.parent;
        readers.push(`<${element.tagName.getText(file)} ${node.getText(file)}>`);
      }
      ts.forEachChild(node, visit);
    };
    visit(file);
    expect(readers).toEqual(["<input value={state.url}>", "<a href={whatsAppShareHref(publicId, state.url)}>"]);
  });
});
