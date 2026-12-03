"""Measure claim decision latency against a running PRISM stack (API on :5080, scoring service on :8000).

Submits N cashless intake claims (complete documents) as the demo claims officer and times each one from the
submission request to the moment the claim leaves Received/Adjudicated. Includes client polling (100 ms).

    python evaluation/scripts/measure_latency.py 50 4      # 50 claims, members from page 4 of the member list

Note: this writes real claims into the demo database.
"""
import json, os, time, urllib.request, random, uuid, statistics, sys
B = os.environ.get("PRISM_API", "http://localhost:5080/api")
def call(path, body=None, tok=None, method=None):
    req = urllib.request.Request(B + path, data=None if body is None else json.dumps(body).encode(), method=method or ("POST" if body is not None else "GET"))
    req.add_header("Content-Type", "application/json")
    if tok: req.add_header("Authorization", "Bearer " + tok)
    with urllib.request.urlopen(req) as r: return json.loads(r.read() or b"null")
tok = call("/auth/login", {"email": "officer@prism.local", "password": "Prism@2026"})["accessToken"]
form = call("/reference/claim-form", tok=tok)
members = call(f"/members?pageSize=100&page={sys.argv[2] if len(sys.argv) > 2 else 4}", tok=tok)["items"]
pkgs = [p for p in form["packages"] if p["code"] in ("PKG-MED-DENGUE", "PKG-MED-PNEUM", "PKG-SURG-APPX", "PKG-MED-AFI")] or form["packages"][:4]
docs = form["requiredDocuments"]["CASHLESS"]
prov = [p for p in form["providers"] if p["network"]]
random.seed(7); times = []; finals = {}
N = int(sys.argv[1]) if len(sys.argv) > 1 else 25
for i in range(N):
    m = members[i]; p = random.choice(pkgs)
    body = {"idempotencyKey": str(uuid.uuid4()), "memberId": m["id"], "providerId": random.choice(prov)["id"], "claimType": "CASHLESS",
            "admissionDate": "2026-11-25", "dischargeDate": "2026-11-28", "packageCode": p["code"], "diagnosisCode": p["allowedDiagnoses"][0],
            "diagnosisDescription": p["description"], "isAccident": p["isAccident"], "roomCategory": "SEMI_PRIVATE",
            "items": [{"category": "ROOM_RENT", "description": "Room", "quantity": 3, "unitPrice": 3000},
                      {"category": "PROFESSIONAL_FEES", "description": "Doctor", "quantity": 1, "unitPrice": 9000},
                      {"category": "PHARMACY", "description": "Medicines", "quantity": 1, "unitPrice": 6500},
                      {"category": "DIAGNOSTICS", "description": "Tests", "quantity": 1, "unitPrice": 4200}],
            "documentsDeclared": docs, "priorConditions": []}
    t0 = time.time(); cid = call("/claims/intake", body, tok)["id"]
    while True:
        st = call(f"/claims/{cid}", tok=tok)["claim"]["state"]
        if st not in ("Received", "Adjudicated"): break
        if time.time() - t0 > 120: st = "TIMEOUT"; break
        time.sleep(0.1)
    times.append(time.time() - t0); finals[st] = finals.get(st, 0) + 1
times.sort()
print(json.dumps({"n": N, "p50_s": round(statistics.median(times), 2), "p95_s": round(times[int(0.95 * len(times)) - 1], 2), "max_s": round(times[-1], 2), "outcomes": finals}))
