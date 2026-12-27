import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import {
  createDriverOfflineOperation,
  driverOperationDefinitions,
  finalizeIdempotencyKey,
  parseDriverOfflineOperation,
  sessionIdempotencyKey,
  transitionIdempotencyKey,
} from "./operation-contract";

const partitionKey = "A".repeat(43);
const operationId = "11111111-1111-4111-8111-111111111111";
const orderId = "22222222-2222-4222-8222-222222222222";

describe("driver offline operation contract", () => {
  it("defines exactly the five canonical transitions, the cash collection and the failed-delivery report", () => {
    expect(driverOperationDefinitions).toEqual({
      CHECK_IN: {
        sourceStatus: "ASSIGNED",
        targetStatus: "AT_PICKUP",
        reason: "DRIVER_CHECK_IN",
        proofType: null,
        transition: true,
      },
      PICKUP_PROOF: {
        sourceStatus: "AT_PICKUP",
        targetStatus: "PICKED_UP",
        reason: "DRIVER_PICKUP_CONFIRMED",
        proofType: "PICKUP_PHOTO",
        transition: true,
      },
      START_TRANSIT: {
        sourceStatus: "PICKED_UP",
        targetStatus: "IN_TRANSIT",
        reason: "DRIVER_TRANSIT_STARTED",
        proofType: null,
        transition: true,
      },
      START_DELIVERY: {
        sourceStatus: "IN_TRANSIT",
        targetStatus: "DELIVERING",
        reason: "DRIVER_DELIVERY_STARTED",
        proofType: null,
        transition: true,
      },
      DELIVERY_PROOF: {
        sourceStatus: "DELIVERING",
        targetStatus: "DELIVERED",
        reason: "DRIVER_DELIVERY_CONFIRMED",
        proofType: "DELIVERY_PHOTO",
        transition: true,
      },
      COD_COLLECTION: {
        sourceStatus: "DELIVERING",
        targetStatus: "DELIVERING",
        reason: "DRIVER_COD_COLLECTED",
        proofType: null,
        transition: false,
      },
      FAILED_DELIVERY: {
        sourceStatus: "DELIVERING",
        targetStatus: "FAILED_ATTEMPT",
        reason: "DRIVER_DELIVERY_FAILED_REPORTED",
        proofType: "DELIVERY_PHOTO",
        transition: true,
      },
    });
  });

  it("captures one immutable UTC timestamp and stable idempotency keys", () => {
    const operation = createDriverOfflineOperation({
      partitionKey,
      orderId,
      kind: "PICKUP_PROOF",
      expectedVersion: 7,
      proof: {
        contentType: "image/png",
        sizeBytes: 1,
        sha256: "a".repeat(64),
      },
      now: () => new Date("2026-07-26T12:34:56.789Z"),
      randomUuid: () => operationId,
    });
    expect(operation.clientOccurredAt).toBe("2026-07-26T12:34:56.789Z");
    expect(operation.createdAt).toBe(operation.clientOccurredAt);
    expect(operation.capturedAt).toBe(operation.clientOccurredAt);
    expect(operation).toMatchObject({
      proofType: "PICKUP_PHOTO",
      contentType: "image/png",
      sizeBytes: 1,
      sha256: "a".repeat(64),
      transitionIdempotencyKey: `drv2-${operationId}-transition`,
      sessionIdempotencyKey: `drv2-${operationId}-session-1`,
      finalizeIdempotencyKey: `drv2-${operationId}-finalize-1`,
    });
    expect(transitionIdempotencyKey(operation.id)).toBe(
      `drv2-${operationId}-transition`,
    );
    expect(sessionIdempotencyKey(operation.id, 1)).toBe(
      `drv2-${operationId}-session-1`,
    );
    expect(finalizeIdempotencyKey(operation.id, 1)).toBe(
      `drv2-${operationId}-finalize-1`,
    );
    expect(sessionIdempotencyKey(operation.id, 2)).not.toBe(
      sessionIdempotencyKey(operation.id, 1),
    );
    expect(finalizeIdempotencyKey(operation.id, 2)).not.toBe(
      finalizeIdempotencyKey(operation.id, 1),
    );
    expect(transitionIdempotencyKey(operation.id)).toBe(
      transitionIdempotencyKey(operation.id),
    );
    for (const key of [
      transitionIdempotencyKey(operation.id),
      sessionIdempotencyKey(operation.id, 1),
      finalizeIdempotencyKey(operation.id, 1),
    ]) {
      expect(key).not.toContain(orderId);
      expect(key).not.toContain(partitionKey);
      expect(key).not.toContain("token");
    }
    expect(parseDriverOfflineOperation(structuredClone(operation))).toEqual(
      operation,
    );
  });

  it("fails closed on extra persisted secret fields and mapping drift", () => {
    const operation = createDriverOfflineOperation({
      partitionKey,
      orderId,
      kind: "CHECK_IN",
      expectedVersion: 1,
      randomUuid: () => operationId,
    });
    expect(() =>
      parseDriverOfflineOperation({
        ...operation,
        authorization: "Bearer secret",
      }),
    ).toThrow();
    expect(() =>
      parseDriverOfflineOperation({
        ...operation,
        reason: "client timestamp in reason",
      }),
    ).toThrow();
    for (const schemaVersion of [1, 2, 4]) {
      expect(() =>
        parseDriverOfflineOperation({
          ...operation,
          schemaVersion,
        }),
      ).toThrow();
    }
    expect(() =>
      parseDriverOfflineOperation({
        ...operation,
        kind: "UNKNOWN",
      }),
    ).toThrow();
    expect(() =>
      parseDriverOfflineOperation({
        ...operation,
        transitionIdempotencyKey: "drv2-untrusted-transition-key",
      }),
    ).toThrow();
  });

  it("rejects proof metadata on simple operations and missing proof metadata", () => {
    expect(() =>
      createDriverOfflineOperation({
        partitionKey,
        orderId,
        kind: "CHECK_IN",
        expectedVersion: 1,
        proof: {
          contentType: "image/png",
          sizeBytes: 1,
          sha256: "a".repeat(64),
        },
        randomUuid: () => operationId,
      }),
    ).toThrow();
    expect(() =>
      createDriverOfflineOperation({
        partitionKey,
        orderId,
        kind: "DELIVERY_PROOF",
        expectedVersion: 1,
        randomUuid: () => operationId,
      }),
    ).toThrow();
  });
});

/**
 * ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (X26 "Solo códigos fijos (Recommended)"): the server accepts from a driver
 * only the AI-04 order_state_machine.driver_reason_codes code of each edge, so every status change the app sends must
 * carry exactly that code. The cash collection changes no status and keeps its own reason, which is no edge code.
 */
describe("driver reason codes (AI-04 driver_reason_codes)", () => {
  const domain = readFileSync(
    resolve(process.cwd(), "../../docs/normative/v0.6/specs/AI-04_DOMAIN_MODEL.yaml"),
    "utf8",
  );
  const block = domain.slice(domain.indexOf("  driver_reason_codes:"), domain.indexOf("decided_pending_translation:"));
  const codesBlock = block.slice(block.indexOf("    codes:\n"));
  const codes = new Map<string, string>();
  let source = "";
  for (const line of codesBlock.split("\n").slice(1)) {
    const sourceMatch = /^ {6}([A-Z_]+):$/.exec(line);
    const edgeMatch = /^ {8}([A-Z_]+): ([A-Z_]+)$/.exec(line);
    if (sourceMatch) source = sourceMatch[1] ?? "";
    else if (edgeMatch) codes.set(`${source}->${edgeMatch[1]}`, edgeMatch[2] ?? "");
  }

  it("reads the 14 driver edges of AI-04", () => {
    expect(codes.size).toBe(14);
  });

  it("sends exactly the AI-04 code of the edge for every status change", () => {
    const transitions = Object.values(driverOperationDefinitions).filter((definition) => definition.transition);
    expect(transitions).toHaveLength(6);
    for (const definition of transitions) {
      expect(codes.get(`${definition.sourceStatus}->${definition.targetStatus}`)).toBe(definition.reason);
    }
  });

  it("keeps the cash collection reason out of the edge codes", () => {
    expect(driverOperationDefinitions.COD_COLLECTION.transition).toBe(false);
    expect([...codes.values()]).not.toContain(driverOperationDefinitions.COD_COLLECTION.reason);
  });
});
