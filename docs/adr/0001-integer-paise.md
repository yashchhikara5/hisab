# ADR: Money is integer paise

All amounts are stored as integer paise plus a currency code. Floats and decimals in matching logic cause silent drift; integer arithmetic makes fee/GST/TDS checks exact and tolerances explicit.
