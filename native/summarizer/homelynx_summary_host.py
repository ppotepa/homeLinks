#!/usr/bin/env python3
"""Restricted bridge to the host user's OpenCode installation.

Only a version check or a transcript summary is accepted. Paths, executable
names and OpenCode state directories come from the host service configuration,
never from a client.
"""

import argparse
import json
import math
import os
from pathlib import Path
import re
import queue
import select
import shutil
import signal
import socket
import socketserver
import stat
import subprocess
import sys
import tempfile
import threading
import time


MESSAGE_LIMIT = 32 * 1024 * 1024
SUMMARIZER = Path(__file__).with_name("homelynx_summarize.py")
MODEL_PATTERN = re.compile(r"[A-Za-z0-9][A-Za-z0-9._/+:\-]{0,199}")


def summary_arguments(request, opencode, input_path, output_path):
    mode = request.get("mode")
    language = request.get("language")
    model = request.get("model")
    fallback = request.get("fallback_models", "")
    offset = request.get("offset")
    title = request.get("title", "")
    chunk_chars = request.get("chunk_chars")
    call_timeout = request.get("call_timeout")
    if mode not in ("normal", "smart"):
        raise ValueError("nieprawidłowy tryb streszczenia")
    if not isinstance(language, str) or not re.fullmatch(r"[a-zA-Z]{2,3}(-[a-zA-Z]{2,8})?", language):
        raise ValueError("nieprawidłowy język")
    if not isinstance(model, str) or not MODEL_PATTERN.fullmatch(model):
        raise ValueError("nieprawidłowy model")
    if not isinstance(fallback, str) or any(not MODEL_PATTERN.fullmatch(item.strip())
                                           for item in fallback.split(",") if item.strip()):
        raise ValueError("nieprawidłowe modele alternatywne")
    if type(offset) not in (int, float) or not math.isfinite(offset) or offset < 0:
        raise ValueError("nieprawidłowy offset")
    if not isinstance(title, str) or len(title) > 4000:
        raise ValueError("nieprawidłowy tytuł")
    if type(chunk_chars) is not int or chunk_chars <= 0 or chunk_chars > MESSAGE_LIMIT:
        raise ValueError("nieprawidłowy rozmiar fragmentu")
    if type(call_timeout) is not int or not 1 <= call_timeout <= 1800:
        raise ValueError("nieprawidłowy limit czasu")
    return [
        sys.executable, "-I", str(SUMMARIZER),
        "--input", str(input_path), "--output", str(output_path),
        f"--opencode={opencode}", f"--mode={mode}", f"--language={language}",
        f"--model={model}", f"--fallback-models={fallback}",
        f"--offset={offset}", f"--title={title}", f"--chunk-chars={chunk_chars}",
        f"--call-timeout={call_timeout}",
    ]


def disconnected(connection):
    readable, _, _ = select.select([connection], [], [], 0)
    return bool(readable) and not connection.recv(1, socket.MSG_PEEK)


class SummaryWorker:
    def __init__(self, opencode, job_timeout):
        self.opencode = opencode
        self.job_timeout = job_timeout
        self.summary_gate = threading.Semaphore(2)

    def version(self):
        version = subprocess.run([self.opencode, "--version"], capture_output=True,
                                 text=True, timeout=4, check=True).stdout.strip()
        return {"type": "result", "exit": 0, "version": f"{version} (host: {self.opencode})"}

    def execute(self, request, send, cancelled):
        if request.get("operation") == "version":
            send(self.version())
        elif request.get("operation") == "summarize":
            with self.summary_gate:
                if not cancelled():
                    self.run_summary(request, send, cancelled)
        else:
            raise ValueError("nieznana operacja")

    def run_summary(self, request, send, cancelled):
        transcript = request.get("transcript")
        if not isinstance(transcript, str):
            raise ValueError("brak transkrypcji")
        with tempfile.TemporaryDirectory(prefix="homelynx-host-summary-") as directory:
            work = Path(directory)
            input_path, output_path = work / "input.srt", work / "summary.txt"
            command = summary_arguments(request, self.opencode, input_path, output_path)
            input_path.write_text(transcript, encoding="utf-8")
            # Use the host user's usual OpenCode state. Prevent accidental
            # recursion if the shell environment already contains this socket.
            env = dict(os.environ)
            env.pop("MEDIA_SUMMARY_HOST_SOCKET", None)
            env.pop("MEDIA_SUMMARY_HOST_QUEUE", None)
            env["PYTHONIOENCODING"] = "utf-8"
            with (work / "stderr.txt").open("w+b") as stderr:
                process = subprocess.Popen(command, cwd=work, env=env, stdout=subprocess.PIPE,
                                           stderr=stderr, start_new_session=os.name != "nt",
                                           creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0)
                lines = queue.Queue()

                def read_output():
                    try:
                        for line in process.stdout:
                            lines.put(line)
                    finally:
                        lines.put(None)

                threading.Thread(target=read_output, daemon=True).start()
                try:
                    deadline = time.monotonic() + self.job_timeout
                    while True:
                        if cancelled():
                            return
                        if time.monotonic() >= deadline:
                            raise TimeoutError("lokalne streszczenie przekroczyło limit czasu")
                        try:
                            line = lines.get(timeout=0.5)
                        except queue.Empty:
                            continue
                        if line is None:
                            break
                        decoded = line.decode(errors="replace").strip()
                        if decoded.startswith(("progress ", "model-")):
                            send({"type": "progress", "line": decoded})
                    exit_code = process.wait(timeout=5)
                    stderr.seek(0, os.SEEK_END)
                    stderr.seek(max(0, stderr.tell() - 4096))
                    error = stderr.read().decode(errors="replace").strip()
                    if exit_code == 0 and output_path.exists():
                        send({"type": "result", "exit": 0,
                              "summary": output_path.read_text(encoding="utf-8")})
                    else:
                        send({"type": "result", "exit": exit_code or 1,
                              "error": error or "brak wyniku lokalnego OpenCode"})
                finally:
                    if process.poll() is None:
                        # The client may have cancelled while a model was running.
                        if os.name == "nt":
                            subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"],
                                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
                            if process.poll() is None:
                                process.kill()
                        else:
                            try:
                                os.killpg(process.pid, signal.SIGKILL)
                            except ProcessLookupError:
                                pass
                        process.wait()
                    process.stdout.close()


class SummaryHandler(socketserver.StreamRequestHandler):
    def send(self, message):
        self.request.sendall((json.dumps(message, ensure_ascii=False) + "\n").encode())

    def handle(self):
        try:
            self.request.settimeout(15)
            raw = self.rfile.readline(MESSAGE_LIMIT + 1)
            if not raw or len(raw) > MESSAGE_LIMIT:
                raise ValueError("nieprawidłowy rozmiar żądania")
            request = json.loads(raw)
            self.request.settimeout(None)
            self.server.worker.execute(request, self.send, lambda: disconnected(self.request))
        except (BrokenPipeError, ConnectionResetError):
            pass
        except Exception as error:
            try:
                self.send({"type": "result", "exit": 1, "error": f"{type(error).__name__}: {error}"})
            except OSError:
                pass


class SummaryServer(getattr(socketserver, "ThreadingUnixStreamServer", socketserver.ThreadingTCPServer)):
    daemon_threads = True

    def __init__(self, path, opencode, job_timeout):
        self.worker = SummaryWorker(opencode, job_timeout)
        super().__init__(path, SummaryHandler)


def atomic_json(path, data):
    temporary = path.with_suffix(".partial")
    temporary.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    for attempt in range(5):
        try:
            os.replace(temporary, path)
            return
        except PermissionError:
            if attempt == 4:
                raise
            time.sleep(0.1)


def serve_queue(root, worker):
    """Windows Docker Desktop bridge through the existing shared data directory."""
    root.mkdir(parents=True, exist_ok=True)
    if os.name == "posix":
        root.chmod(0o700)
    active = {}
    version = worker.version()

    def cancelled(job):
        heartbeat = job / "heartbeat"
        try:
            return (job / "cancelled").exists() or time.time() - heartbeat.stat().st_mtime > 30
        except FileNotFoundError:
            return True

    def process_job(job):
        def send(message):
            if message["type"] == "result":
                atomic_json(job / "result.json", message)
            else:
                with (job / "events.jsonl").open("a", encoding="utf-8") as handle:
                    handle.write(json.dumps(message, ensure_ascii=False) + "\n")
        try:
            request_path = job / "running.json"
            if request_path.stat().st_size > MESSAGE_LIMIT:
                raise ValueError("nieprawidłowy rozmiar żądania")
            request = json.loads(request_path.read_text(encoding="utf-8"))
            worker.execute(request, send, lambda: cancelled(job))
        except Exception as error:
            if not cancelled(job):
                try:
                    send({"type": "result", "exit": 1, "error": f"{type(error).__name__}: {error}"})
                except OSError:
                    pass

    while True:
        try:
            atomic_json(root / "status.json", version)
        except PermissionError:
            pass  # Docker Desktop may briefly hold the status file open.
        for job, thread in list(active.items()):
            if not thread.is_alive():
                active.pop(job)
        for job in root.iterdir():
            if not re.fullmatch(r"job-[0-9a-f]{32}", job.name) or not job.is_dir() or job.is_symlink() or job in active:
                continue
            if job.resolve().parent != root.resolve():
                continue
            if cancelled(job):
                try:
                    if time.time() - job.stat().st_mtime > 120:
                        shutil.rmtree(job, ignore_errors=True)
                except FileNotFoundError:
                    pass
                continue
            request = job / "request.json"
            if (job / "running.json").exists() and not (job / "result.json").exists():
                # The previous host process was interrupted. Report the failure
                # instead of leaving a still-connected client waiting indefinitely.
                try:
                    atomic_json(job / "result.json", {"type": "result", "exit": 1,
                                "error": "lokalna usługa OpenCode została zrestartowana"})
                except OSError:
                    pass
                continue
            if request.is_file() and not request.is_symlink() and len(active) < 4:
                try:
                    os.replace(request, job / "running.json")
                except OSError:
                    continue
                thread = threading.Thread(target=process_job, args=(job,), daemon=True)
                active[job] = thread
                thread.start()
        time.sleep(0.5)


def main():
    parser = argparse.ArgumentParser()
    transport = parser.add_mutually_exclusive_group(required=True)
    transport.add_argument("--socket")
    transport.add_argument("--queue")
    parser.add_argument("--opencode", required=True)
    parser.add_argument("--job-timeout", type=int, default=1800)
    args = parser.parse_args()
    if args.queue:
        serve_queue(Path(args.queue), SummaryWorker(args.opencode, args.job_timeout))
        return
    path = Path(args.socket)
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists() or path.is_symlink():
        existing = path.lstat()
        if not stat.S_ISSOCK(existing.st_mode) or existing.st_uid != os.getuid():
            raise RuntimeError("odmowa nadpisania pliku gniazda")
        path.unlink()
    with SummaryServer(str(path), args.opencode, args.job_timeout) as server:
        os.chmod(path, 0o660)
        print(f"Native OpenCode summary service ready: {path}", flush=True)
        try:
            server.serve_forever()
        finally:
            path.unlink(missing_ok=True)


if __name__ == "__main__":
    main()
