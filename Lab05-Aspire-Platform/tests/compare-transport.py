"""
Лаб. 06 — порівняння тривалості агрегувального запиту HTTP (Лаб. 05) vs gRPC.

Запуск (платформа піднята через AppHost; транспорт задає AppHost):
    python tests/compare-transport.py <мітка> [повторів]

Для кожної наявної оренди скрипт робить <повторів> запитів через Gateway
з заголовком "Cache-Control: no-cache" — Aggregator при цьому НЕ бере
відповідь із Redis, а щоразу опитує сервіси. Враховується meta.totalMs,
яку міряє сам Aggregator. Перший прохід — прогрівання (з'єднання, кеші
сервісів), він не враховується, тож обидва транспорти в рівних умовах.
"""
import json
import statistics
import sys
import urllib.error
import urllib.request

GATEWAY = "http://localhost:5001"
label = sys.argv[1] if len(sys.argv) > 1 else "run"
repeats = int(sys.argv[2]) if len(sys.argv) > 2 else 20


def full(rental_id):
    req = urllib.request.Request(
        f"{GATEWAY}/api/aggregator/rentals/{rental_id}/full",
        headers={"Cache-Control": "no-cache"})
    with urllib.request.urlopen(req) as r:
        return json.load(r)["meta"]


ids = []
for i in range(1, 50):
    try:
        full(i)                    # прогрівання + пошук наявних оренд
        ids.append(i)
    except urllib.error.HTTPError:
        pass

samples, transport = [], None
for _ in range(repeats):
    for i in ids:
        meta = full(i)
        transport = meta.get("transport")
        samples.append(meta["totalMs"])

samples.sort()
print(json.dumps({
    "label": label,
    "transport": transport,
    "rentals": len(ids),
    "requests": len(samples),
    "avgMs": round(statistics.mean(samples), 1),
    "medianMs": statistics.median(samples),
    "p90Ms": samples[int(len(samples) * 0.9) - 1],
    "p99Ms": samples[int(len(samples) * 0.99) - 1],
}, ensure_ascii=False))
