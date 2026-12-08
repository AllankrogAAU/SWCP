#!/usr/bin/env python3
import json, sqlite3, sys, time, urllib.request, uuid
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from subprocess import DEVNULL, run

API = "http://172.25.11.240"
TERMINAL = {"COMPLETED", "FAILED"}

def request(path, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(API + path, data=data)
    req.add_header("Accept", "application/json")
    if data:
        req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", "Bearer " + token)
    with urllib.request.urlopen(req, timeout=15) as response:
        return response.status, json.loads(response.read())

def login_student(number, run_id):
    username, password = f"recovery_{run_id}_{number:02}", "RecoveryTest123!"
    status, _ = request("/api/auth/register", {"username": username, "password": password})
    if status != 201:
        raise RuntimeError(f"Register {username}: HTTP {status}")
    status, result = request("/api/auth/login", {"username": username, "password": password})
    if status != 200 or not result.get("accessToken"):
        raise RuntimeError(f"Login {username}: HTTP {status}")
    return result["accessToken"]

def statuses(items):
    def get_status(item):
        sid, token = item
        code, result = request(f"/api/submissions/{sid}", token=token)
        if code != 200:
            raise RuntimeError(f"Read submission {sid}: HTTP {code}")
        return result["status"]
    with ThreadPoolExecutor(max_workers=50) as pool:
        return list(pool.map(get_status, items))

def main(worker):
    category = "correct" if worker == "llm-worker" else "infinite_loop_unconditional"
    processing = "LLM_PROCESSING" if worker == "llm-worker" else "SANDBOX_PROCESSING"
    with sqlite3.connect(f"file:{Path(__file__).resolve().parents[1] / 'data/submissions.sqlite'}?mode=ro", uri=True) as db:
        programs = db.execute(
            "SELECT assignment_title, source_code, standard_input FROM submissions "
            "WHERE category=? ORDER BY record_id", (category,)
        ).fetchall()
    run_id = uuid.uuid4().hex[:8]
    first_token = login_student(1, run_id)
    code, assignments = request("/api/assignments/", token=first_token)
    if code != 200:
        raise RuntimeError(f"List assignments: HTTP {code}")
    assignment_ids = {a["title"]: a["id"] for a in assignments}
    programs = [p for p in programs if p[0] in assignment_ids][:50]
    if len(programs) < 50:
        raise RuntimeError(f"Only {len(programs)} matching {category} programs found")
    submissions = []
    for i, (title, source, stdin) in enumerate(programs, 1):
        token = first_token if i == 1 else login_student(i, run_id)
        code, result = request("/api/submissions/", {
            "assignmentId": assignment_ids[title], "sourceCode": source,
            "standardInput": stdin, "llmBackend": "local", "action": "submit",
        }, token)
        if code not in (200, 201, 202):
            raise RuntimeError(f"Submit student {i}: HTTP {code}")
        submissions.append((str(result["submissionId"]), token))
    gate = time.monotonic() + 60
    while time.monotonic() < gate:
        current = statuses(submissions)
        if current.count(processing) >= 5:
            break
        if all(s in TERMINAL for s in current):
            print("INVALID")
            return
        time.sleep(2)
    else:
        print("INVALID")
        return
    started = time.monotonic()
    run(["kubectl", "delete", "pod", "-n", "swcp", "-l",
         f"app.kubernetes.io/name={worker}", "--grace-period=0", "--force"],
        check=True, stdout=DEVNULL)
    deadline = started + 480
    while True:
        current = statuses(submissions)
        if all(s in TERMINAL for s in current) or time.monotonic() >= deadline:
            break
        time.sleep(min(2, max(0, deadline - time.monotonic())))
    elapsed = time.monotonic() - started
    completed, failed = current.count("COMPLETED"), current.count("FAILED")
    unfinished = len(submissions) - completed - failed
    result = "PASS" if unfinished == 0 and elapsed <= 300 else "FAIL"
    print(f"{worker} completed={completed} failed={failed} unfinished={unfinished} seconds={elapsed:.1f} {result}")

if __name__ == "__main__":
    if len(sys.argv) != 2 or sys.argv[1] not in {"llm-worker", "c-sandbox"}:
        sys.exit("Usage: recovery_test.py llm-worker | c-sandbox")
    main(sys.argv[1])
