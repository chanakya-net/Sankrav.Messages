# Prints everything about RabbitMQ that must be the same after a copy, as short as possible: Azure returns only the last 4,096 bytes. Lines
# that start with "Now" may differ. Worker creates the accounts of the products again after a restore. maintain-vm.sh runs this on the VM.
import hashlib, json, re, sqlite3, sys

definitions, queues = (json.load(open(f"/staging/{name}")) for name in ("definitions", "queues"))
own = {"sankrav-provisioner", "sankrav-worker", "mb-agent", "mb-controller"}

def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True).encode()).hexdigest()[:16]

def entries(name, keep=lambda entry: True):
    return sorted((entry for entry in definitions.get(name, []) if keep(entry)), key=lambda entry: json.dumps(entry, sort_keys=True))

users = [dict(user) for user in entries("users", lambda user: user["name"] in own)]
for user in users:
    # Every new pod gives these two new passwords.
    if user["name"] in ("sankrav-provisioner", "mb-agent"):
        del user["password_hash"]
permissions = [entries(name, lambda entry: entry["user"] in own) for name in ("permissions", "topic_permissions")]
# RabbitMQ makes the exchanges "amq." itself, and after a restore one fewer.
topology = [entries(name, lambda entry: not str(entry.get("name")).startswith("amq."))
    for name in ("vhosts", "queues", "exchanges", "bindings", "policies", "parameters")]
# The owner's account for RabbitMQ's page, with the same rules as in the agent's backup.py. If it may do more, it counts as unknown.
viewer = [user["tags"] for user in entries("users", lambda user: user["name"] == "viewer")]
viewer_rights = [entry[kind] for entry in entries("permissions", lambda entry: entry["user"] == "viewer")
    for kind in ("configure", "read", "write")]
only_looks = viewer == [["monitoring"]] and all(right == "^$" for right in viewer_rights)
known = own | {"viewer"} if only_looks else own
others = [user["name"] for user in entries("users") if user["name"] not in known]
unknown = [name for name in others if not re.fullmatch("mb-[0-9a-f]{32}", name)]

if {queue["name"] for queue in queues} != {queue["name"] for queue in definitions["queues"] if queue["vhost"] == "dev"}:
    sys.exit("RabbitMQ does not give the numbers of every queue.")
counts = {queue["name"]: [queue["messages"], queue["messages_ready"], queue["messages_unacknowledged"]] for queue in queues}
if not all(type(count) is int for numbers in counts.values() for count in numbers):
    sys.exit("A queue has no numbers yet.")
total, ready, taken = (sum(numbers[place] for numbers in counts.values()) for place in range(3))

database = sqlite3.connect("file:/staging/agent/registry.sqlite3?mode=rw", uri=True)
if database.execute("PRAGMA integrity_check").fetchone()[0] != "ok":
    sys.exit("The ledger is damaged.")
accounts = database.execute("SELECT * FROM accounts ORDER BY name").fetchall()

print("Own accounts:", len(users), digest([users, permissions]))
print("Unknown accounts:", ", ".join(unknown) or "none")
print("Queues:", len(definitions["queues"]), "with their settings", digest(topology))
print("Ledger:", len(accounts), "accounts, of which retired", sum(row[3] for row in accounts), digest(accounts))
print("Messages:", total)
for name, numbers in sorted(counts.items()):
    if numbers[0]:
        print(f"  {name}: {numbers[0]}")
# The total of a queue also counts the messages that it keeps back until later.
print(f"Now: {ready} ready, {taken} being delivered, {total - ready - taken} delayed until later")
print("Now:", len(others) - len(unknown), "accounts of products")
print("Now: viewer is", "there and may only look" if only_looks else "there and MAY DO MORE THAN LOOK" if viewer else "absent")
