"""Resolve one direct draw selected by ordinal or by a probe-session draw key."""

import re


def selected_ordinal(record):
    pair = record['drawPair']
    key = pair.get('requestedKey')
    if key is None:
        ordinal = pair['requestedOrdinal']
        if type(ordinal) is not int or ordinal < 1:
            raise ValueError('Invalid requested direct-draw ordinal.')
        return ordinal
    if (not isinstance(key, str) or not re.fullmatch('[0-9a-f]{16}',key)
            or pair['requestedOrdinal'] is not None
            or not re.fullmatch('[0-9a-f]{32}',record['drawIdentitySession'])):
        raise ValueError('Invalid session-scoped key selection.')
    matches = [r['drawOrdinal'] for r in record['events'] if r.get('drawKey') == key]
    if type(pair['keyMatchCount']) is not int or pair['keyMatchCount'] != len(matches):
        raise ValueError('Native key match count differs from the recorded eligible rows.')
    matched = pair['matchedOrdinal']
    if not matches:
        if matched is not None or pair['directDrawOrdinalCaptured'] is not None or pair['status'] == 'captured':
            raise ValueError('Native key result contradicts the absence of an eligible row.')
        return None
    if type(matched) is not int or matched != matches[0] or matched < 1:
        raise ValueError('Selected ordinal differs from the first eligible matching draw.')
    if pair['status'] == 'captured' and pair['directDrawOrdinalCaptured'] != matched:
        raise ValueError('Captured ordinal differs from the key-selected row.')
    return matched
