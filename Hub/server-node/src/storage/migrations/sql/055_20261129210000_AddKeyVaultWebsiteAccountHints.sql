-- Migration 055: 20261129210000_AddKeyVaultWebsiteAccountHints

ALTER TABLE "key_vault_entries" ADD "username_hint" TEXT;
