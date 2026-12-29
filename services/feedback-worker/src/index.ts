import { handleRequest } from "./handler";
import { parseRetentionDays, pruneExpiredRecords } from "./retention";
import type { Env } from "./types";

export default {
  async fetch(
    request: Request,
    env: Env,
    ctx: ExecutionContext,
  ): Promise<Response> {
    return handleRequest(request, env, { ctx });
  },

  async scheduled(
    controller: ScheduledController,
    env: Env,
    ctx: ExecutionContext,
  ): Promise<void> {
    const nowMs =
      typeof controller?.scheduledTime === "number" &&
      Number.isFinite(controller.scheduledTime) &&
      controller.scheduledTime > 0
        ? controller.scheduledTime
        : Date.now();
    const retentionDays = parseRetentionDays(env);

    const task = pruneExpiredRecords(
      env.FEEDBACK_DB,
      retentionDays,
      nowMs,
    ).then(
      (result) => {
        console.log(
          `[feedback-worker] Scheduled retention prune completed (retentionDays=${retentionDays}, feedbackDeleted=${result.feedbackDeleted}, rateLimitsDeleted=${result.rateLimitsDeleted}).`,
        );
      },
      () => {
        console.error("[feedback-worker] Scheduled retention prune failed.");
      },
    );

    if (ctx && typeof ctx.waitUntil === "function") {
      ctx.waitUntil(task);
    }
    await task;
  },
};
