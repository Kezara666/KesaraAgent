"""
Makes the password hash for the web app login. Run it, type a password, and copy the printed line into .env.

Usage:
    python scripts/dev/make-password-hash.py

The password is not saved anywhere. Only the hash is printed.
"""

import base64
import getpass
import hashlib
import os

ITERATIONS = 600_000


def main():
    password = getpass.getpass("New password (at least 12 characters): ")
    if len(password) < 12:
        raise SystemExit("Use at least 12 characters.")
    if password != getpass.getpass("Type it again: "):
        raise SystemExit("The two entries did not match.")

    salt = os.urandom(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, ITERATIONS, 32)
    encoded_salt = base64.b64encode(salt).decode("ascii")
    encoded_key = base64.b64encode(key).decode("ascii")
    print()
    print("Copy this line into .env:")
    print(f"AGENT_PASSWORD_HASH=pbkdf2-sha256${ITERATIONS}${encoded_salt}${encoded_key}")


if __name__ == "__main__":
    main()
