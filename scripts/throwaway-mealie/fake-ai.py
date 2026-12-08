#!/usr/bin/env python3
"""A stand-in for an OpenAI-compatible AI provider, so a throwaway Mealie can run its AI recipe import with no
real provider or API key (see docs/UPGRADING.md). Nothing leaves the machine.

Usage: fake-ai.py [port]    (default 9940; the provider's base URL is then http://127.0.0.1:<port>/v1)

It answers the two steps every Mealie AI import needs and turns down the optional ones, which Mealie skips:
- OpenAICompiledSource (transcribe the source): returns the text it was sent. It can't read photos, so for
  those it returns a canned recipe card named "MCP Smoke Photo Card".
- OpenAIRecipe (build the recipe): takes the name from a "Title: " line, ingredients from "Ingredient: "
  lines and steps from "Step: " lines.
"""
import json
import re
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PHOTO_CARD = "Title: MCP Smoke Photo Card\nIngredient: 1 cup flour\nIngredient: 1 egg\nStep: Mix and bake."


def user_content(body):
    """The text of the user messages, and how many images came with them."""
    texts, images = [], 0
    for message in body.get("messages", []):
        if message.get("role") != "user":
            continue
        content = message.get("content")
        if isinstance(content, str):
            texts.append(content)
            continue
        for part in content or []:
            if part.get("type") == "text":
                texts.append(part.get("text", ""))
            elif part.get("type") == "image_url":
                images += 1
    return "\n".join(texts), images


def build_recipe(text):
    def lines(label):
        return [m.strip() for m in re.findall(rf"^[ \t]*{label}:[ \t]*(.+)$", text, re.MULTILINE)]

    titles = lines("Title")
    return {
        "name": titles[0] if titles else "Untitled",
        "description": None,
        "recipe_yield": None,
        "total_time": None,
        "prep_time": None,
        "perform_time": None,
        "ingredients": [{"title": None, "text": line} for line in lines("Ingredient")],
        "instructions": [{"title": None, "text": line} for line in lines("Step")],
        "notes": [],
        "nutrition": None,
    }


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or b"{}")
        if not self.path.rstrip("/").endswith("/chat/completions"):
            return self.reply(404, {"error": {"message": f"the fake AI has no {self.path}"}})

        schema = ((body.get("response_format") or {}).get("json_schema") or {}).get("name", "")
        text, images = user_content(body)
        if schema == "OpenAICompiledSource":
            answer = {"contains_recipe": True, "content": PHOTO_CARD if images else text,
                      "language": "English", "image_url": None}
        elif schema == "OpenAIRecipe":
            answer = build_recipe(text)
        else:
            # 400, not 500: the OpenAI client retries 5xx, which would only slow the optional steps down.
            return self.reply(400, {"error": {"message": f"the fake AI doesn't do {schema or 'that'}"}})

        self.reply(200, {
            "id": "chatcmpl-fake",
            "object": "chat.completion",
            "created": int(time.time()),
            "model": body.get("model") or "fake",
            "choices": [{"index": 0, "finish_reason": "stop",
                         "message": {"role": "assistant", "content": json.dumps(answer)}}],
            "usage": {"prompt_tokens": 0, "completion_tokens": 0, "total_tokens": 0},
        })

    def reply(self, status, payload):
        data = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, fmt, *args):
        sys.stderr.write("fake-ai: " + (fmt % args) + "\n")


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 9940
    print(f"fake AI listening on http://127.0.0.1:{port}/v1", flush=True)
    ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
