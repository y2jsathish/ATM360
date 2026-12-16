# certificates-template

No certificate or private key is shipped. `New-Atm360DevCertificates.ps1` creates a DEV CA, the server certificate and the ATM client certificate(s) in an output folder **outside** this package. For production, request certificates from your PKI:

* Server certificate: subject = the host name clients use, EKU serverAuth, installed in `LocalMachine\My`, private key readable by the two service accounts.
* ATM client certificate: **CN = the terminal id** (at most 32 characters, equal to `Transport:TerminalId` and to the terminal registered in `core.ATM`), EKU clientAuth, one per ATM, private key non-exportable on the ATM.
* The issuing CA must be in `LocalMachine\Root` (or `CA` with the root) on the server so the chain validates. Set `AgentRevocationMode` to `Online` or `Offline` and publish a CRL or OCSP.
