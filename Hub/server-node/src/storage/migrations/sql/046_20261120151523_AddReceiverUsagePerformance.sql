-- Migration 046: 20261120151523_AddReceiverUsagePerformance

ALTER TABLE "receiver_usage_entries" ADD "output_throughput_json" TEXT;

ALTER TABLE "receiver_usage_entries" ADD "turn_duration_ms" INTEGER;
