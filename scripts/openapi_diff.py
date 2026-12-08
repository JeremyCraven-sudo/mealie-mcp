"""Diff two Mealie OpenAPI documents for the endpoints mealie-mcp calls.

Schemas are flattened into "path: type" lines so renamed schema classes (v3.31 renamed
most of them by stage) don't show up as noise; only real shape changes do.

Usage: python3 -I scripts/openapi_diff.py docs/mealie-openapi-<old>.json docs/mealie-openapi-<new>.json

Keep USED in step with the requests in src/MealieMcp/Mealie/MealieClient.cs.
"""
import json
import re
import sys

USED = [
    ("get", "/api/recipes"),
    ("get", "/api/recipes/{}"),
    ("patch", "/api/recipes/{}"),
    ("post", "/api/recipes/create/url"),
    ("post", "/api/parser/ingredients"),
    ("get", "/api/foods"),
    ("get", "/api/foods/{}"),
    ("put", "/api/foods/{}"),
    ("post", "/api/foods"),
    ("get", "/api/groups/labels"),
    ("get", "/api/households/shopping/lists"),
    ("post", "/api/households/shopping/lists"),
    ("get", "/api/households/shopping/lists/{}"),
    ("put", "/api/households/shopping/lists/{}"),
    ("post", "/api/households/shopping/lists/{}/recipe"),
    ("post", "/api/households/shopping/items/create-bulk"),
    ("put", "/api/households/shopping/items"),
    ("get", "/api/households/mealplans"),
    ("post", "/api/households/mealplans"),
    ("get", "/api/households/mealplans/{}"),
    ("put", "/api/households/mealplans/{}"),
    ("delete", "/api/households/mealplans/{}"),
]

MAX_DEPTH = 7


def norm(path):
    return re.sub(r"\{[^}]+\}", "{}", path)


class Spec:
    def __init__(self, path):
        with open(path, encoding="utf-8") as f:
            self.doc = json.load(f)
        self.schemas = self.doc.get("components", {}).get("schemas", {})
        self.paths = {norm(p): v for p, v in self.doc["paths"].items()}

    def resolve(self, schema):
        name = None
        while "$ref" in schema:
            name = schema["$ref"].rsplit("/", 1)[-1]
            schema = self.schemas[name]
        return schema, name

    def flatten(self, schema, prefix, out, depth=0, stack=()):
        schema, name = self.resolve(schema)
        if name and name in stack:
            out.add(f"{prefix}: <recursive>")
            return
        if name:
            stack = stack + (name,)
        if depth > MAX_DEPTH:
            out.add(f"{prefix}: <depth limit>")
            return

        variants = schema.get("anyOf") or schema.get("oneOf")
        if schema.get("allOf") and len(schema["allOf"]) == 1:
            merged = dict(schema)
            inner = merged.pop("allOf")[0]
            self.flatten({**self.resolve(inner)[0], **{k: v for k, v in merged.items() if k != "title"}},
                         prefix, out, depth, stack)
            return
        if variants:
            non_null = [v for v in variants if self.resolve(v)[0].get("type") != "null"]
            for v in non_null:
                self.flatten(v, prefix, out, depth, stack)
            return

        t = schema.get("type")
        if t == "array":
            self.flatten(schema.get("items", {}), prefix + "[]", out, depth + 1, stack)
            return
        if t == "object" or "properties" in schema:
            props = schema.get("properties", {})
            required = set(schema.get("required", []))
            if schema.get("additionalProperties") is False:
                out.add(f"{prefix}: <object, extra fields forbidden>")
            if not props:
                out.add(f"{prefix}: object")
            for key, sub in props.items():
                desc = self.describe(sub)
                req = " (required)" if key in required else ""
                out.add(f"{prefix}.{key}: {desc}{req}")
                inner, _ = self.resolve(sub)
                if self.has_structure(inner):
                    self.flatten(sub, f"{prefix}.{key}", out, depth + 1, stack)
            return
        # Scalar at the top level (e.g. a string response).
        out.add(f"{prefix}: {self.describe(schema)}")

    def has_structure(self, schema):
        schema, _ = self.resolve(schema)
        variants = schema.get("anyOf") or schema.get("oneOf") or schema.get("allOf") or []
        if any(self.has_structure(v) for v in variants):
            return True
        if schema.get("type") == "array":
            return self.has_structure(schema.get("items", {}))
        return schema.get("type") == "object" or "properties" in schema

    def describe(self, schema):
        resolved, name = self.resolve(schema)
        variants = resolved.get("anyOf") or resolved.get("oneOf")
        if variants:
            parts = sorted({self.describe(v) for v in variants})
            desc = "|".join(parts)
        elif resolved.get("allOf") and len(resolved["allOf"]) == 1:
            desc = self.describe(resolved["allOf"][0])
        elif "enum" in resolved:
            desc = "enum(" + ",".join(map(str, resolved["enum"])) + ")"
        elif resolved.get("type") == "array":
            desc = "array<" + self.describe(resolved.get("items", {})) + ">"
        elif resolved.get("type") == "object" or "properties" in resolved:
            desc = "object"
        else:
            desc = resolved.get("type", "any")
            if "format" in resolved:
                desc += f"({resolved['format']})"
        for src in (schema, resolved):
            if "default" in src:
                desc += f" default={json.dumps(src['default'])}"
                break
        return desc

    def endpoint_lines(self, method, path):
        op = self.paths.get(path, {}).get(method)
        if op is None:
            return None
        out = set()
        for p in op.get("parameters", []):
            p, _ = self.resolve(p)
            req = " (required)" if p.get("required") else ""
            out.add(f"param {p['in']}:{p['name']}: {self.describe(p.get('schema', {}))}{req}")
        body = op.get("requestBody", {}).get("content", {})
        for ctype, media in body.items():
            self.flatten(media.get("schema", {}), f"body[{ctype}]", out)
        for code, resp in op.get("responses", {}).items():
            if not code.startswith("2"):
                continue
            content = resp.get("content", {})
            if not content:
                out.add(f"response {code}: <no body>")
            for ctype, media in content.items():
                lines = set()
                self.flatten(media.get("schema", {}), f"response {code}", lines)
                # v3.31 marks defaulted response fields as required; that and defaults are noise for a client.
                out.update(re.sub(r" default=.*$", "", l.replace(" (required)", "")) for l in lines)
        for sec in op.get("security", []) or []:
            out.add("security: " + ",".join(sec))
        return out


def main():
    old, new = Spec(sys.argv[1]), Spec(sys.argv[2])
    print(f"old: {old.doc['info'].get('version')}  new: {new.doc['info'].get('version')}")
    for method, path in USED:
        a, b = old.endpoint_lines(method, path), new.endpoint_lines(method, path)
        print(f"\n== {method.upper()} {path}")
        if a is None and b is None:
            print("   (missing in both)")
            continue
        if b is None:
            print("   REMOVED in new")
            continue
        if a is None:
            print("   ADDED in new")
            continue
        removed, added = sorted(a - b), sorted(b - a)
        if not removed and not added:
            print("   unchanged")
        for line in removed:
            print(f" - {line}")
        for line in added:
            print(f" + {line}")

    print("\n== Paths added in new")
    for p in sorted(set(new.paths) - set(old.paths)):
        print(f" + {','.join(m.upper() for m in new.paths[p] if m in ('get','post','put','patch','delete'))} {p}")
    print("\n== Paths removed in new")
    for p in sorted(set(old.paths) - set(new.paths)):
        print(f" - {p}")
    print("\n== Methods added/removed on existing paths")
    for p in sorted(set(old.paths) & set(new.paths)):
        ma = {m for m in old.paths[p] if m in ("get", "post", "put", "patch", "delete")}
        mb = {m for m in new.paths[p] if m in ("get", "post", "put", "patch", "delete")}
        if ma != mb:
            print(f"   {p}: {sorted(ma)} -> {sorted(mb)}")


if __name__ == "__main__":
    main()
