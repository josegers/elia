# Elia Belgium B2C-to-B2B Offtake Nomination Onboarding & AKS Runbook

This guide walks through cutting over from manual submissions on `https://nominations.elia.be/B2C/` to automated B2B XML nominations from **Azure AKS**.

---

## 1. Prerequisites from Elia's Energy Scheduling Office

Contact Elia's Energy Scheduling Office (`dngridaccess@elia.be`) or download the official package from the Elia Customer Extranet ([Elia Nominations Page](https://www.elia.be/en/customers/customer-tools-and-extranet/nominations)):

1. **Official B2B E-Nomination Implementation Guide & XSDs:**
   - Place Elia's official `.xsd` files into `schemas/elia/` (replacing or supplementing the baseline ENTSO-E IEC 62325-451-2 v5.1 / 451-1 v7.0 schemas).
   - Update `EliaB2B:EndpointUrl` in `deploy/k8s/02-configmap.yaml` to match Elia's **Acceptance (ACC)** and **Production (PROD)** endpoints.
2. **BRP EIC & Access Point EAN-18 Verification:**
   - Open the Blazor UI `/settings` page and set your registered **16-character BRP Party EIC** and your **18-digit GS1 EAN Access Points** (Direct Elia connections or DSO Global Access Points such as Fluvius / ORES / Sibelga).
3. **mTLS Client Certificate Registration:**
   - Generate your X.509 client certificate (`.pfx`) according to Elia's Certificate Authority rules in the B2B Implementation Guide.
   - Upload the certificate into **Azure Key Vault** (`elia-b2b-client-cert`), mounted automatically into AKS pods at `/mnt/secrets-store/elia-b2b-client.pfx` via `deploy/k8s/01-secret-provider-keyvault.yaml`.
   - The service continuously checks certificate `NotAfter` validity and triggers a live SignalR alert banner 30 days (Warning) and 7 days (Critical) prior to expiration.

---

## 2. Static Outbound Egress IP on Azure AKS (Required for Elia Firewall Whitelisting)

Elia's B2B gateway requires a static whitelisted source IP. Attach an **Azure NAT Gateway** with a dedicated Static Public IP to your AKS node subnet:

```bash
# 1. Create a static Standard Public IP
az network public-ip create \
  --resource-group <RG_NAME> \
  --name pip-elia-b2b-egress \
  --sku Standard \
  --allocation-method Static

# 2. Create the Azure NAT Gateway bound to that static IP
az network nat gateway create \
  --resource-group <RG_NAME> \
  --name nat-elia-b2b \
  --public-ip-addresses pip-elia-b2b-egress \
  --idle-timeout 10

# 3. Associate the NAT Gateway with your AKS node subnet
az network vnet subnet update \
  --resource-group <VNET_RG_NAME> \
  --vnet-name <AKS_VNET_NAME> \
  --name <AKS_NODE_SUBNET_NAME> \
  --nat-gateway nat-elia-b2b

# 4. Retrieve the exact IPv4 address to send to dngridaccess@elia.be for whitelisting
az network public-ip show \
  --resource-group <RG_NAME> \
  --name pip-elia-b2b-egress \
  --query ipAddress -o tsv
```

---

## 3. Parallel Run & B2C Emergency Fallback SOP

1. **Acceptance (ACC) Testing:** Point `EliaB2B__Environment=Acceptance` to Elia's ACC environment and submit a normal 96-quarter day, an Intraday revision (`v2`), and verify `A01` ACK in `/audit`.
2. **Production Cutover:** Enable `AutoSubmitWithSafetyChecks` in `/settings` (e.g., auto-submit at `13:45 CET`, 45 minutes ahead of the `14:30 CET` Day-Ahead gate closure).
3. **Emergency B2C Fallback:** If an external network disruption ever prevents B2B transmission near `14:30 CET`, open the day's schedule in Blazor and click **Export B2C Fallback CSV** (or **Download CIM XML**) for immediate manual upload on `https://nominations.elia.be/B2C/`.
