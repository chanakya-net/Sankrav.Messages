#!/usr/bin/env python3
"""Interactive Dev Meta setup. Only credential-free status is written to stdout."""
import getpass
import hmac
import json
import re
import subprocess
import signal
import secrets
import sys
import time
import urllib.error
import urllib.request
import warnings
import uuid

SUB = "POC Deployments"
VAULT = "kv-sankrav-msg-dev"
GRAPH = "https://graph.facebook.com/v25.0/"
warnings.simplefilter("error", getpass.GetPassWarning)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def az(*args):
    raw = subprocess.check_output(["az", *args, "--only-show-errors", "-o", "json"], stderr=subprocess.DEVNULL)
    return json.loads(raw) if raw.strip() else None


def call(url, token, value=None):
    request = urllib.request.Request(url, headers={"Authorization": "Bearer " + token,
                                     "Content-Type": "application/json"},
                                     method="GET" if value is None else "PUT",
                                     data=None if value is None else json.dumps({"value": value}).encode())
    with urllib.request.build_opener(NoRedirect).open(request, timeout=20) as response:
        return json.load(response)


def ask(label, pattern):
    while True:
        value = getpass.getpass(label + " (hidden): ").strip()
        if re.fullmatch(pattern, value):
            return value
        print("Invalid format. Please enter only the requested value.")


def collect():
    print("Sankrav Messages | Real WhatsApp Dev account | Input hidden")
    print("Use the new account. No messages will be sent. Ctrl+C cancels.")
    if len(sys.argv) != 1:
        if len(sys.argv) != 4 or any(not re.fullmatch(r"[1-9][0-9]{4,24}", x) for x in sys.argv[1:]):
            raise ValueError("Expected app, WABA, phone IDs")
        print("Pre-filled App ID, WABA ID, Phone number ID:", *sys.argv[1:])
    while True:
        waba = sys.argv[2] if len(sys.argv) == 4 else ask("WhatsApp Business Account ID (WABA ID)", r"[1-9][0-9]{4,24}")
        phone = sys.argv[3] if len(sys.argv) == 4 else ask("Phone number ID from WhatsApp API Setup, not the phone number", r"[1-9][0-9]{4,24}")
        token = ask("Meta access token (messaging and template management)", r"[!-~]{32,4096}")
        try:
            phones = call(GRAPH + waba + "/phone_numbers?fields=id&limit=100", token)
            if not any(item["id"] == phone for item in phones["data"]):
                print("Phone ID not found under this WABA. Check the account and try again.")
                continue
            call(GRAPH + waba + "/message_templates?fields=id,status&limit=1", token)
        except urllib.error.HTTPError as exc:
            try:
                code = int(json.load(exc)["error"]["code"])
            except (KeyError, ValueError, TypeError):
                code = 0
            print(f"Meta check failed (HTTP {exc.code}, Meta code {code}). Check token, IDs and permissions.")
            continue
        break
    print("Meta confirmed the sender/account link and template read access.")
    app = sys.argv[1] if len(sys.argv) == 4 else ask("Meta App ID (optional for media samples, Enter to skip)", r"(?:[1-9][0-9]{4,24})?")
    app_secret = ask("Meta App Secret for signed callbacks (Enter to defer)", r"(?:[!-~]{16,512})?")
    result = {"meta-waba-id": waba, "meta-phone-id": phone, "meta-access-token": token}
    if app:
        result["meta-app-id"] = app
    if app_secret:
        if app_secret == token:
            raise ValueError("App secret must differ from token")
        result["meta-webhook-secret"] = app_secret
    return result


def repair(vault_request):
    app = vault_request("meta-app-id")
    phone = vault_request("meta-phone-id")
    token = vault_request("meta-access-token")
    if not all([app, phone, token]) or not all(re.fullmatch("[0-9]{5,25}", item) for item in (app, phone)):
        raise ValueError("Missing account metadata")
    print("App ID", app, "| Use App settings > Basic > App secret > Show")
    print("Do NOT paste the access token, ID, phone number or a webhook verification token.")
    while True:
        secret = ask("Paste only the App Secret and press Enter", "[a-fA-F0-9]{32}")
        try:
            if call(GRAPH + app + "?fields=id", app + "|" + secret).get("id") != app:
                raise ValueError("Unexpected app")
            print("App secret verified. Checking access token binding.")
            proof = hmac.digest(secret.encode(), token.encode(), "sha256").hex()
            if call(GRAPH + phone + "?fields=id&appsecret_proof=" + proof, token).get("id") != phone:
                raise ValueError("Unexpected sender")
        except urllib.error.HTTPError as error:
            print("Meta rejected the app or token check. HTTP", error.code, "No change made. Ctrl+C cancels.")
            continue
        vault_request("meta-webhook-secret", secret)
        if vault_request("meta-webhook-secret") != secret:
            raise ValueError("Storage verification failed")
        print("META_SECRET_VERIFIED. Both Meta checks passed, vault verified. No message sent.")
        return


def store(values):
    account = az("account", "show", "--subscription", SUB)
    sub = account["id"]
    vault = az("keyvault", "show", "-n", VAULT, "--subscription", sub)
    if not (sub == vault["id"].split("/")[2] and account["tenantId"] == vault["properties"]["tenantId"] and vault["resourceGroup"].lower() == "sankrav-dev-messaging"
            and vault["properties"]["vaultUri"] == f"https://{VAULT}.vault.azure.net/"):
        raise ValueError("Unexpected subscription or vault")
    actor = az("rest", "--subscription", sub, "--url", "https://graph.microsoft.com/v1.0/me?$select=id")["id"]
    if values is None:
        def scoped_request(name, value=None):
            if value is not None and name != "meta-webhook-secret":
                raise ValueError("Only the app secret can be updated")
            return call(vault["properties"]["vaultUri"] + "secrets/" + name + "?api-version=7.5",
                        az("account", "get-access-token", "--subscription", sub, "--resource",
                           "https://vault.azure.net")["accessToken"], value)["value"]
        repair(scoped_request)
        return
    grant_name = str(uuid.uuid4())
    grant = az("role", "assignment", "create", "--subscription", sub, "--assignee-object-id", actor,
               "--assignee-principal-type", "User", "--role", "Key Vault Secrets Officer", "--scope", vault["id"],
               "--name", grant_name, "--description", "Temporary Messages Dev Meta import")
    if grant["name"] != grant_name:
        raise RuntimeError("Unexpected role assignment")
    try:
        token = az("account", "get-access-token", "--subscription", sub, "--resource", "https://vault.azure.net")["accessToken"]
        print("Waiting for temporary vault access. Leave this window open.")
        def vault_request(name, value=None):
            url = vault["properties"]["vaultUri"] + "secrets/" + name + "?api-version=7.5"
            for attempt in range(72):
                try:
                    return call(url, token, value)["value"]
                except urllib.error.HTTPError as exc:
                    if exc.code == 404 and value is None:
                        return None
                    if exc.code not in (403, 429, 500, 502, 503, 504) or attempt == 71:
                        print("Vault HTTP status", exc.code, "for", name)
                        raise
                    time.sleep(5)

        if "meta-webhook-secret" in values and not vault_request("meta-webhook-verify"):
            values["meta-webhook-verify"] = secrets.token_hex(32)
        for key, value in values.items():
            current = vault_request(key)
            if current is not None and current != value:
                sys.exit("Refusing to replace an existing secret without an explicit rotation.")
            if current is None:
                vault_request(key, value)
            if vault_request(key) != value:
                raise ValueError("Secret verification failed")
            print(key, "saved and verified")
    finally:
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        try:
            az("role", "assignment", "delete", "--subscription", sub, "--ids", grant["id"])
        except Exception:
            print("Temporary role cleanup required:", grant["id"])
            raise
    print("META_DEV_IMPORT_OK. Temporary access removed. No messages were sent.")


if __name__ == "__main__":
    try:
        if not sys.stdin.isatty():
            raise ValueError("Requires a private terminal")
        values = None if sys.argv[1:] == ["--repair-app-secret"] else collect()
        while True:
            try:
                store(values)
                break
            except (urllib.error.URLError, subprocess.CalledProcessError, TimeoutError) as failure:
                print("Import failed:", type(failure).__name__)
                if input("Keep this window open. Press Enter to retry the same values or type cancel: "):
                    sys.exit("Cancelled.")
    except (KeyboardInterrupt, EOFError):
        sys.exit("Cancelled. No message sent.")
    except Exception as error:
        sys.exit("Setup incomplete (" + type(error).__name__ + "). Check vault access. No message sent.")
