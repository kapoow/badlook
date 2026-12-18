"""Seeds the test mail server with a few messages that cover what Badlook handles.

Run by reset.sh. Talks to the server the way a client does (IMAP APPEND, SMTP), so it doubles as a
smoke test of the server. Reusable helpers for scripted "other computer" changes live here too.
"""

import imaplib
import os
import re
import smtplib
import ssl
import time
from email.message import EmailMessage
from email.utils import format_datetime, make_msgid
from datetime import datetime, timedelta, timezone

HOST = "localhost"
IMAP_PORT = 3993
SMTP_PORT = 3465
PASSWORD = "badlook-test"
ALICE = "alice@badlook.test"
BOB = "bob@badlook.test"
CERT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "docker-data", "ssl", "cert.pem")


def tls_context():
    return ssl.create_default_context(cafile=CERT)


def imap(user):
    client = imaplib.IMAP4_SSL(HOST, IMAP_PORT, ssl_context=tls_context())
    client.login(user, PASSWORD)
    return client


def delimiter(client):
    _, data = client.list('""', '""')
    match = re.search(rb'\) "(.)"', data[0])
    return match.group(1).decode() if match else "/"


def create_folder(client, name):
    client.create(f'"{name}"')
    client.subscribe(f'"{name}"')


def message(sender, to, subject, body, days_ago=0, html=None, attachments=()):
    msg = EmailMessage()
    msg["From"] = sender
    msg["To"] = to
    msg["Subject"] = subject
    msg["Date"] = format_datetime(datetime.now(timezone.utc) - timedelta(days=days_ago))
    msg["Message-ID"] = make_msgid(domain="badlook.test")
    msg.set_content(body)
    if html:
        msg.add_alternative(html, subtype="html")
    for filename, content, maintype, subtype in attachments:
        msg.add_attachment(content, maintype=maintype, subtype=subtype, filename=filename)
    return msg


def append(client, folder, msg, flags=""):
    date = imaplib.Time2Internaldate(time.time())
    status, _ = client.append(f'"{folder}"', flags, date, msg.as_bytes())
    assert status == "OK", f"APPEND to {folder} failed"


def seed_alice():
    client = imap(ALICE)
    sep = delimiter(client)
    create_folder(client, "Projekt")
    create_folder(client, f"Projekt{sep}2026")

    append(client, "INBOX", message(
        BOB, ALICE, "Möte på fredag?",
        "Hej Alice,\n\nKan vi ses på fredag kl 10 för att gå igenom kvartalsrapporten?\n\nMvh\nBob",
        days_ago=3), r"(\Seen)")
    append(client, "INBOX", message(
        "Newsletter <news@example.com>", ALICE, "Monthly update (HTML with a remote image)",
        "Plain-text part of the newsletter.",
        days_ago=2,
        html='<html><body><h1 style="color:#2563eb">Monthly update</h1>'
             '<p>This newsletter has a <b>remote image</b> that must not load automatically:</p>'
             '<img src="https://example.com/tracker.png" width="1" height="1">'
             '<script>alert("scripts must never run")</script>'
             '<ul><li>Item one</li><li>Item two</li></ul></body></html>'))
    append(client, "INBOX", message(
        BOB, ALICE, "Report with attachments",
        "The report is attached, plus the raw numbers.",
        days_ago=1,
        attachments=[
            ("report.txt", b"Quarterly report\n\nRevenue: up\nCosts: down\n", "text", "plain"),
            ("numbers.csv", b"month,revenue\njan,100\nfeb,120\n", "text", "csv"),
        ]), r"(\Flagged)")
    append(client, "INBOX", message(BOB, ALICE, "Unread: lunch tomorrow?", "Sushi or pizza?"))
    append(client, "Projekt", message(BOB, ALICE, "Project kickoff notes", "Notes from the kickoff.", days_ago=10), r"(\Seen)")
    append(client, f"Projekt{sep}2026", message(BOB, ALICE, "2026 planning (in a subfolder)", "Plans for 2026.", days_ago=5), r"(\Seen)")
    client.logout()


def send(sender, to, subject, body):
    with smtplib.SMTP_SSL(HOST, SMTP_PORT, context=tls_context()) as smtp:
        smtp.login(sender, PASSWORD)
        smtp.send_message(message(sender, to, subject, body))


def wait_for_messages(user, folder="INBOX", count=1, timeout=30):
    for _ in range(timeout):
        client = imap(user)
        client.select(f'"{folder}"', readonly=True)
        _, data = client.search(None, "ALL")
        client.logout()
        if len(data[0].split()) >= count:
            return
        time.sleep(1)
    raise TimeoutError(f"{user} {folder} didn't get {count} message(s)")


def main():
    seed_alice()
    send(ALICE, BOB, "Hello from Alice (sent over SMTP)", "This one went through Postfix and Dovecot's delivery.")
    wait_for_messages(BOB)
    print(f"Seeded {ALICE} (INBOX, Projekt, Projekt/2026) and {BOB} (INBOX, delivered over SMTP)")


if __name__ == "__main__":
    main()
