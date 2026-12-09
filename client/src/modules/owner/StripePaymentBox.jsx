import React, { useState, useEffect, useMemo } from 'react';
import { loadStripe } from '@stripe/stripe-js';
import { Elements, PaymentElement, useStripe, useElements } from '@stripe/react-stripe-js';
import { useQueryClient } from '@tanstack/react-query';
import { ShieldCheck, ExternalLink } from 'lucide-react';
import { usePrefs, PrimaryButton, Banner, Skeleton, egp } from '../../ui/kit.jsx';
import { post } from '../../api/http.js';
import { k } from '../../api/hooks.js';

const stripeInstanceCache = new Map();

function getStripeInstance(publishableKey) {
  if (!publishableKey) return null;
  if (!stripeInstanceCache.has(publishableKey)) {
    stripeInstanceCache.set(publishableKey, loadStripe(publishableKey));
  }
  return stripeInstanceCache.get(publishableKey);
}

function StripeCheckoutInnerForm({ invoiceId, reqId, totalMinor, onSettled, colors }) {
  const stripe = useStripe();
  const elements = useElements();
  const qc = useQueryClient();
  const { t, isAr } = usePrefs();
  const [isLoading, setIsLoading] = useState(false);
  const [isRedirecting, setIsRedirecting] = useState(false);
  const [errMsg, setErrMsg] = useState('');

  const handleConfirm = async (e) => {
    if (e?.preventDefault) e.preventDefault();
    if (!stripe || !elements || !invoiceId) return;
    setErrMsg('');
    setIsLoading(true);
    try {
      const origin = typeof window !== 'undefined' ? window.location.origin : '';
      const reqPart = reqId ? `id=${encodeURIComponent(reqId)}&` : '';
      const returnUrl = `${origin}/#/C15?${reqPart}invoiceId=${encodeURIComponent(invoiceId)}`;

      const { error, paymentIntent } = await stripe.confirmPayment({
        elements,
        confirmParams: { return_url: returnUrl },
        redirect: 'if_required',
      });

      if (error) {
        setErrMsg(error.message || t('Card payment could not be authorized.', 'تعذر تفويض عملية الدفع عبر البطاقة.'));
        setIsLoading(false);
        return;
      }

      if (paymentIntent?.id) {
        await post(`/payments/invoices/${invoiceId}/stripe/confirm`, {
          paymentIntentId: paymentIntent.id,
        });
        await qc.invalidateQueries({ queryKey: k.invoices });
        if (reqId) {
          await qc.invalidateQueries({ queryKey: ['invoices', 'request', reqId] });
          await qc.invalidateQueries({ queryKey: ['requests', reqId] });
        }
        await qc.invalidateQueries({ queryKey: k.requests });
        await qc.invalidateQueries({ queryKey: k.wallet });
        onSettled?.(paymentIntent.id);
      }
    } catch (ex) {
      setErrMsg(ex?.message || t('Could not verify Stripe payment.', 'تعذر التحقق من عملية الدفع عبر Stripe.'));
      setIsLoading(false);
    }
  };

  const handleHostedCheckout = async () => {
    if (!invoiceId) return;
    setErrMsg('');
    setIsRedirecting(true);
    try {
      const origin = typeof window !== 'undefined' ? window.location.origin : '';
      const session = await post(`/payments/invoices/${invoiceId}/stripe/checkout-session`, {
        returnBaseUrl: origin,
      });
      if (session?.url && typeof window !== 'undefined') {
        window.location.assign(session.url);
        return;
      }
      setIsRedirecting(false);
    } catch (ex) {
      setErrMsg(ex?.message || t('Could not open Stripe Checkout.', 'تعذر فتح صفحة الدفع على Stripe.'));
      setIsRedirecting(false);
    }
  };

  return (
    <form onSubmit={handleConfirm} className="space-y-3" data-testid="stripe-elements-form">
      {errMsg && <Banner tone="danger" title={errMsg} />}
      <div
        className="rounded-xl p-3 border"
        style={{ backgroundColor: colors.surface, borderColor: colors.border }}
      >
        <PaymentElement id="stripe-payment-element" options={{ layout: 'tabs' }} />
      </div>

      <PrimaryButton
        type="submit"
        testId="screen-primary"
        disabled={!stripe || !elements || isLoading || isRedirecting}
      >
        {isLoading
          ? t('Confirming with Stripe...', 'جارٍ تأكيد الدفع عبر Stripe...')
          : `${t('Pay with Stripe', 'ادفع عبر Stripe')} (${egp(totalMinor, isAr)})`}
      </PrimaryButton>

      <button
        type="button"
        data-testid="stripe-hosted-checkout-btn"
        onClick={handleHostedCheckout}
        disabled={isLoading || isRedirecting}
        className="w-full py-2.5 px-3 rounded-xl text-xs font-bold flex items-center justify-center gap-1.5 transition-opacity hover:opacity-90"
        style={{ backgroundColor: colors.surface2, border: `1px solid ${colors.border}`, color: colors.text2 }}
      >
        <ExternalLink size={13} />
        <span>
          {isRedirecting
            ? t('Opening Stripe Checkout...', 'جارٍ فتح صفحة Stripe...')
            : t('Or open full Stripe Checkout page', 'أو الدفع عبر صفحة Stripe المستقلة')}
        </span>
      </button>
    </form>
  );
}

export default function StripePaymentBox({ invoiceId, reqId, totalMinor, onSettled, colors }) {
  const { t, isAr, isDark } = usePrefs();
  const [intentData, setIntentData] = useState(null);
  const [loadingIntent, setLoadingIntent] = useState(false);
  const [intentErr, setIntentErr] = useState('');

  useEffect(() => {
    let active = true;
    if (!invoiceId) return undefined;
    setLoadingIntent(true);
    setIntentErr('');
    post(`/payments/invoices/${invoiceId}/stripe/intent`, {})
      .then((res) => {
        if (!active) return;
        setIntentData(res);
        setLoadingIntent(false);
      })
      .catch((ex) => {
        if (!active) return;
        setIntentErr(ex?.message || t('Stripe is temporarily unavailable.', 'خدمة Stripe غير متاحة مؤقتاً.'));
        setLoadingIntent(false);
      });
    return () => {
      active = false;
    };
  }, [invoiceId]);

  const stripePromise = useMemo(
    () => getStripeInstance(intentData?.publishableKey),
    [intentData?.publishableKey]
  );

  const elementsOptions = useMemo(() => {
    if (!intentData?.clientSecret) return null;
    return {
      clientSecret: intentData.clientSecret,
      locale: isAr ? 'ar' : 'en',
      appearance: {
        theme: isDark ? 'night' : 'stripe',
        variables: {
          colorPrimary: '#E51C23',
          borderRadius: '10px',
          fontSizeBase: '13px',
        },
      },
    };
  }, [intentData?.clientSecret, isAr, isDark]);

  if (!invoiceId || loadingIntent) {
    return (
      <div className="py-3 space-y-2" data-testid="stripe-loading">
        <Skeleton rows={3} />
      </div>
    );
  }

  if (intentErr) {
    return <Banner tone="danger" title={intentErr} />;
  }

  if (!stripePromise || !elementsOptions) {
    return null;
  }

  return (
    <div className="space-y-3" data-testid="stripe-payment-container">
      <div
        className="flex items-center justify-between px-3 py-2 rounded-xl text-[11px] font-semibold"
        style={{ backgroundColor: colors.surface2, border: `1px solid ${colors.border}`, color: colors.text2 }}
      >
        <span className="inline-flex items-center gap-1.5">
          <ShieldCheck size={14} style={{ color: colors.success }} />
          <span>{t('Secured by Stripe 256-bit TLS encryption', 'مؤمن بالكامل عبر بوابة Stripe المشفرة')}</span>
        </span>
        <span className="font-mono font-bold uppercase" style={{ color: colors.accent }}>Stripe</span>
      </div>

      <Elements stripe={stripePromise} options={elementsOptions}>
        <StripeCheckoutInnerForm
          invoiceId={invoiceId}
          reqId={reqId}
          totalMinor={totalMinor}
          onSettled={onSettled}
          colors={colors}
        />
      </Elements>
    </div>
  );
}
