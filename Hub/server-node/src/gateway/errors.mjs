import crypto from 'node:crypto';
import {
  BusinessError,
  HARNESS_LANGUAGE,
  parseAcceptLanguage,
} from '../contracts/errors.mjs';
import { TenantRuntimeError } from '../tenant/index.mjs';

/**
 * Exact gateway error localization table matching `ServiceText.LocalizeGatewayMessage`.
 */
const ZH_CN_GATEWAY_MESSAGES = Object.freeze({
  'The server has reached its configured tenant capacity.': '服务端已达到配置的租户数量上限。',
  'The enrollment request exceeds 4 KiB.': '注册请求体积超过 4 KiB 限制。',
  'The request body is not valid contract JSON.': '请求体不是有效的契约 JSON。',
  'The request is not valid contract JSON.': '请求体不是有效的契约 JSON。',
  'The request body could not be read.': '无法读取请求内容。',
  'The tenant service is unavailable; retry shortly.': '租户服务当前不可用，请稍后重试。',
  'An enrollment request is required.': '缺少注册请求体。',
  'A stable client ID and a name of 1–80 characters are required.': '需要提供稳定的客户端 ID 以及 1–80 个字符的名称。',
  'A server enrollment credential is required.': '需要提供服务端注册凭据。',
  'A private enrollment key of at least 32 characters is required.': '需要至少 32 个字符的私有注册密钥。',
  'A stable client installation identity is required.': '需要提供稳定的客户端安装标识。',
  'The enrollment header and client identity do not match.': '请求头中的注册信息与客户端身份不一致。',
  'This credential cannot create another client tenant.': '此凭据无权创建更多客户端租户。',
  'The enrollment credential does not authorize this client installation.': '注册凭据未授权此客户端安装实例。',
  'This client installation does not hold the original enrollment proof.': '当前客户端安装实例未持有原始注册凭据。',
  'The tenant worker identity did not match its route.': '租户工作进程身份与路由不匹配。',
  'The credential does not authorize this tenant route.': '当前凭据无权访问此租户路由。',
  'A desktop administration token is required.': '需要桌面端管理令牌。',
  'A bearer credential is required.': '需要提供访问凭据。',
  'The bearer token is not recognized.': '无法识别该访问令牌。',
  'The tenant gateway is stopping.': '租户网关正在停止中。',
  'The tenant service could not start.': '无法启动租户服务。',
  'A tenant credential store is unavailable; retry shortly.': '租户凭据存储当前不可用，请稍后重试。',
  'The request Host or browser Origin is not allowed.': '不允许该请求的 Host 或浏览器 Origin。',
  'The request exceeds the gateway body limit.': '请求体积超过了网关限制。',
  'The requested endpoint does not exist.': '请求的接口端点不存在。',
});

/**
 * Localize known gateway failure messages for `zh-CN` while preserving English baseline.
 * @param {string} message
 * @param {'zh-CN' | 'en' | null | undefined} language
 * @returns {string}
 */
export function localizeGatewayMessage(message, language) {
  if (language !== HARNESS_LANGUAGE.zhCn) {
    return message;
  }
  return Object.hasOwn(ZH_CN_GATEWAY_MESSAGES, message)
    ? ZH_CN_GATEWAY_MESSAGES[message]
    : message;
}

/**
 * Resolve normalized status, wire code, and localized message from gateway/runtime errors
 * without ever echoing raw credentials, filesystem paths, or internal stack traces.
 * @param {unknown} error
 * @param {string | null | undefined} acceptLanguageHeader
 * @returns {{ statusCode: number, code: string, message: string, retryable: boolean }}
 */
export function formatGatewayErrorPayload(error, acceptLanguageHeader) {
  const language = parseAcceptLanguage(acceptLanguageHeader);
  let statusCode = 503;
  let code = 'SERVICE_UNREACHABLE';
  let rawMessage = 'The tenant service is unavailable; retry shortly.';

  if (error instanceof TenantRuntimeError) {
    statusCode = Number.isInteger(error.statusCode) ? error.statusCode : 503;
    code = error.code || 'SERVICE_UNREACHABLE';
    rawMessage = error.message || rawMessage;
  } else if (error instanceof BusinessError) {
    statusCode = Number.isInteger(error.httpStatus) ? error.httpStatus : 422;
    code = error.code || 'VALIDATION_ERROR';
    rawMessage = error.message || rawMessage;
  } else if (error instanceof SyntaxError) {
    statusCode = 422;
    code = 'VALIDATION_ERROR';
    rawMessage = 'The request is not valid contract JSON.';
  }

  return {
    statusCode,
    code,
    message: localizeGatewayMessage(rawMessage, language),
    retryable: statusCode === 503,
  };
}

/**
 * Write a structured JSON response with `Cache-Control: no-store`.
 * @param {import('node:http').ServerResponse} res
 * @param {number} statusCode
 * @param {unknown} body
 * @param {string} [method]
 */
export function writeGatewayJson(res, statusCode, body, method = 'GET') {
  if (res.headersSent || res.writableEnded) return;
  const serialized = JSON.stringify(body);
  res.writeHead(statusCode, {
    'Cache-Control': 'no-store',
    'Content-Type': 'application/json; charset=utf-8',
  });
  if (method === 'HEAD') {
    res.end();
    return;
  }
  res.end(serialized);
}

/**
 * Write a standardized `TenantGateway` JSON error envelope matching `WriteErrorAsync`.
 * @param {import('node:http').IncomingMessage} req
 * @param {import('node:http').ServerResponse} res
 * @param {unknown} error
 */
export function writeGatewayError(req, res, error) {
  if (res.headersSent || res.writableEnded) {
    req.socket?.destroy();
    return;
  }
  const formatted = formatGatewayErrorPayload(error, req?.headers?.['accept-language']);
  writeGatewayJson(
    res,
    formatted.statusCode,
    {
      request_id: `req-${crypto.randomUUID().replaceAll('-', '')}`,
      error: {
        code: formatted.code,
        message: formatted.message,
        retryable: formatted.retryable,
      },
    },
    req?.method,
  );
}
