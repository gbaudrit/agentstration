"""Require a lifecycle proof to create a bank reserved for Agentstration."""

import base64
import hashlib
import hmac
import os

from hindsight_api.extensions.operation_validator import (
    OperationValidatorExtension,
    ValidationResult,
)


class AgentstrationBankGuard(OperationValidatorExtension):
    def __init__(self, config=None):
        super().__init__(config)
        self.bank_key = base64.b64decode(
            os.environ["AGENTSTRATION_HINDSIGHT_BANK_KEY"], validate=True
        )
        if len(self.bank_key) != 32:
            raise ValueError("The Agentstration bank key must be 32 bytes.")

    async def validate_retain(self, ctx):
        return ValidationResult.accept()

    async def validate_recall(self, ctx):
        return ValidationResult.accept()

    async def validate_reflect(self, ctx):
        return ValidationResult.accept()

    async def validate_create_bank(self, ctx):
        if not ctx.bank_id.startswith("agentstration-"):
            return ValidationResult.accept()
        received = (ctx.request_context.extra_headers or {}).get(
            "x-agentstration-bank-create", ""
        )
        expected = hmac.new(
            self.bank_key,
            ("agentstration:ensure:" + ctx.bank_id).encode(),
            hashlib.sha256,
        ).hexdigest()
        if received.isascii() and hmac.compare_digest(received, expected):
            return ValidationResult.accept()
        return ValidationResult.reject("An authorized Store lifecycle operation must create this bank.")
