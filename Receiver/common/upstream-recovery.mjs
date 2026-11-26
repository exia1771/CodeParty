export const upstreamRetryDelay = attempt => Math.min(60000, 5000 * 2 ** Math.min(4, attempt - 1));

export const UPSTREAM_RECOVERY_PROMPT = '上一轮模型服务暂时出错，现仅在这个原生会话继续原任务，沿用原 action_id 与权限范围。'
  + '先读取本会话已经保留的工具调用及结果，从尚未完成的步骤继续。已成功执行的命令不要重复执行，已发出的消息不要重复发送。'
  + '如果某项操作结果未知，先用只读方式核实实际状态，不要把未知当成失败直接重做。不要从头重新执行原始任务。';
