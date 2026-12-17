#!/usr/bin/env python3
"""Mock danmu_api for offline tests.

Behaviour mirrors the live-verified quirks the plugins rely on:
- /match returns episode 101 for Conan, which serves ZERO comments.
- /search/episodes lists 101 and 102; 102 has real comments.
Base path includes a token segment: /testtoken/api/v2/...
"""
import json
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import urlparse, parse_qs

COMMENTS = [
    {"cid": 1, "p": "1.500,1,16777215,0", "m": "前方高能"},
    {"cid": 2, "p": "2.000,5,16711680,0", "m": "顶部红字"},
    {"cid": 3, "p": "3.250,4,65280,0", "m": "底部绿字"},
    {"cid": 4, "p": "10.000,1,16777215,0", "m": "柯南君！"},
]

XML = ('<?xml version="1.0" encoding="UTF-8"?><i><chatserver>chat.bilibili.com</chatserver>'
       '<d p="1.500,1,25,16777215,0,0,0,0">前方高能</d></i>')


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        pass

    def _json(self, obj):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        path = urlparse(self.path).path
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else b""
        if path.endswith("/api/v2/match"):
            req = json.loads(body.decode("utf-8") or "{}")
            name = req.get("fileName", "")
            if "柯南" in name or "Conan" in name:
                self._json({"success": True, "isMatched": True, "matches": [{
                    "episodeId": 101, "animeId": 10, "animeTitle": "名侦探柯南",
                    "episodeTitle": "珍本藏书库的怪事（来源A）", "typeDescription": "TV动画"}]})
            else:
                self._json({"success": True, "isMatched": False, "matches": []})
            return
        self.send_response(404)
        self.end_headers()

    def do_GET(self):
        parsed = urlparse(self.path)
        path, qs = parsed.path, parse_qs(parsed.query)
        if path.endswith("/api/v2/search/episodes"):
            self._json({"success": True, "animes": [{
                "animeId": 10, "animeTitle": "名侦探柯南", "typeDescription": "TV动画",
                "episodes": [
                    {"episodeId": 101, "episodeTitle": "珍本藏书库的怪事（来源A）"},
                    {"episodeId": 102, "episodeTitle": "珍本藏书库的怪事（来源B）"}]}]})
            return
        if "/api/v2/comment/" in path:
            episode_id = path.rsplit("/", 1)[-1]
            fmt = (qs.get("format") or ["json"])[0]
            if fmt == "xml":
                body = XML.encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "text/xml; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            if episode_id == "102":
                self._json({"count": len(COMMENTS), "comments": COMMENTS})
            else:
                self._json({"count": 0, "comments": []})
            return
        self.send_response(404)
        self.end_headers()


if __name__ == "__main__":
    HTTPServer(("127.0.0.1", 19321), Handler).serve_forever()
