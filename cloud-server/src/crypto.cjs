'use strict';

const crypto = require('node:crypto');

/**
 * 使用 AES-256-GCM 加密明文，支持 AAD（防止跨设备/跨用户密文替换）。
 * 格式与旧推送服务 v2 密文格式完全兼容。
 */
function encryptText(value, encryptionKey, aad = '') {
  if (!Buffer.isBuffer(encryptionKey) || encryptionKey.length !== 32) {
    throw new Error('加密密钥必须是 32 字节 Buffer');
  }
  const iv = crypto.randomBytes(12);
  const cipher = crypto.createCipheriv('aes-256-gcm', encryptionKey, iv);
  const hasAad = typeof aad === 'string' && aad.length > 0;
  if (hasAad) {
    cipher.setAAD(Buffer.from(aad, 'utf8'));
  }
  const encrypted = Buffer.concat([cipher.update(String(value), 'utf8'), cipher.final()]);
  const payload = {
    iv: iv.toString('base64'),
    tag: cipher.getAuthTag().toString('base64'),
    data: encrypted.toString('base64'),
  };
  return JSON.stringify(hasAad ? { v: 2, ...payload } : payload);
}

/**
 * 解密 AES-256-GCM 密文；当 payload.v === 2 时强制校验 AAD。
 */
function decryptText(encoded, encryptionKey, aad = '') {
  if (!Buffer.isBuffer(encryptionKey) || encryptionKey.length !== 32) {
    throw new Error('加密密钥必须是 32 字节 Buffer');
  }
  const payload = JSON.parse(encoded);
  if (
    !payload ||
    typeof payload !== 'object' ||
    typeof payload.iv !== 'string' ||
    typeof payload.tag !== 'string' ||
    typeof payload.data !== 'string'
  ) {
    throw new Error('加密数据格式无效');
  }
  const iv = Buffer.from(payload.iv, 'base64');
  const tag = Buffer.from(payload.tag, 'base64');
  const data = Buffer.from(payload.data, 'base64');
  if (iv.length !== 12 || tag.length !== 16) {
    throw new Error('加密数据 IV 或认证标签长度无效');
  }
  const decipher = crypto.createDecipheriv('aes-256-gcm', encryptionKey, iv, { authTagLength: 16 });
  if (payload.v === 2) {
    if (typeof aad !== 'string' || aad.length === 0) {
      throw new Error('加密数据缺少 AAD 认证上下文');
    }
    decipher.setAAD(Buffer.from(aad, 'utf8'));
  }
  decipher.setAuthTag(tag);
  return Buffer.concat([decipher.update(data), decipher.final()]).toString('utf8');
}

module.exports = { encryptText, decryptText };
