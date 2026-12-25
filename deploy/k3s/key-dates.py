"""Prints the dates of the login keys in a folder: key-dates.py FOLDER. Fails if a new one can be made at any moment.

Same rules as in ASP.NET Core: an app uses the key that became active last. It looks once a day, and makes a new key when that one, and
the key after it, end within three days. If the one in use has ended or is revoked, it makes one at once.
"""
import datetime, pathlib, re, sys
import xml.etree.ElementTree as xml

def when(text):
    day, zone = re.fullmatch(r"(.{19})(?:\.\d+)?(Z|[+-]\d\d:\d\d)", text.strip()).groups()
    return datetime.datetime.fromisoformat(day + zone.replace("Z", "+00:00"))

keys, revoked, all_before = [], set(), None
for file in sorted(pathlib.Path(sys.argv[1]).iterdir()):
    root = xml.parse(file).getroot()
    if root.tag == "key":
        dates = (when(root.findtext(name)) for name in ("activationDate", "expirationDate", "creationDate"))
        keys.append((*dates, root.get("id").lower()))
    elif root.tag == "revocation":
        name = root.find("key").get("id").lower()
        if name == "*":
            date = when(root.findtext("revocationDate"))
            all_before = max(all_before or date, date)
        else:
            revoked.add(name)
    else:
        sys.exit(f"{file.name} is neither a key nor a revocation.")

def is_revoked(key):
    return key[3] in revoked or (all_before is not None and key[2] < all_before)

def in_use(at):
    active = [key for key in keys if key[0] <= at + datetime.timedelta(minutes=5)]
    key = max(active, key=lambda key: key[0], default=None)
    return key if key and not is_revoked(key) and key[1] > at else None

now = datetime.datetime.now(datetime.timezone.utc)
for key in sorted(keys):
    note = "  revoked" if is_revoked(key) else ""
    print(f"{key[3]}  active from {key[0]:%Y-%m-%d %H:%M}  until {key[1]:%Y-%m-%d %H:%M} UTC{note}")
key = in_use(now)
if key is None:
    sys.exit("No key can be used now. Each side would make its own new one.")
following = in_use(key[1])
while following and following[1] > key[1]:
    key, following = following, in_use(following[1])
due = key[1] - datetime.timedelta(days=3)
print(f"In use now: {in_use(now)[3]}")
print(f"The next new key can be made from {due:%Y-%m-%d %H:%M} UTC on.")
if due <= now:
    sys.exit("That can happen at any moment, on each side separately.")
