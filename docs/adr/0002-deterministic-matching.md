# ADR: Deterministic matching over ML

Matching rules run in a fixed priority order and record which rule fired. Finance users must be able to explain every match to an auditor; a confidence score from a model cannot do that. Manual decisions feed learned mappings instead.
