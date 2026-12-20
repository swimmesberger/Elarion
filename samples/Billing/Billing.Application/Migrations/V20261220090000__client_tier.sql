-- A client's tier, stored by its name. Every existing client is on the free tier; Premium clients get their receipts read
-- first (ScanReceipt chooses the queue by it when the receipt is uploaded).
ALTER TABLE clients ADD COLUMN tier text NOT NULL DEFAULT 'Free';
